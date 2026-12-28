namespace Helix.Processing

open System
open System.Collections.Generic
open System.Globalization
open System.Text
open Helix
open Helix.Adapters.Language

/// Builds structure-preserving embedding units from fused document structure.
/// Unit length follows the source element or subsection. A fixed token window is not used.
module StructuralUnits =
    let private defaultContext = 128000
    let private maxDepth = 16
    // Rank 1 opens a chapter-level division. Rank 2 opens an article or section.
    let private rankOne =
        [| "chapter"; "part"; "title"; "глава"; "част"; "дял"; "poglavlje"; "dio"; "glava"; "kapitola"; "část"; "hlava"
           "kapitel"; "del"; "afsnit"; "hoofdstuk"; "deel"; "peatükk"; "osa"; "luku"; "chapitre"; "partie"; "titre"
           "teil"; "titel"; "κεφάλαιο"; "μέρος"; "τίτλος"; "fejezet"; "rész"; "cím"; "caibidil"; "cuid"; "capo"
           "parte"; "titolo"; "nodaļa"; "daļa"; "skyrius"; "dalis"; "kapitolu"; "parti"; "rozdział"; "część"; "tytuł"
           "capítulo"; "parte"; "título"; "capitol"; "parte"; "titlu"; "časť"; "poglavje"; "capítulo"; "kapitel"; "avdelning" |]

    let private rankTwo =
        [| "article"; "section"; "annex"; "schedule"; "art"; "sect"; "член"; "раздел"; "приложение"; "članak"; "odjeljak"
           "článek"; "oddíl"; "artikel"; "afdeling"; "paragrahv"; "artikla"; "pykälä"; "section"; "annexe"; "abschnitt"
           "anhang"; "άρθρο"; "τμήμα"; "παράρτημα"; "cikk"; "szakasz"; "airteagal"; "alt"; "articolo"; "sezione"
           "allegato"; "pants"; "straipsnis"; "artikolu"; "artykuł"; "dział"; "załącznik"; "artigo"; "secção"; "anexo"
           "articol"; "secțiune"; "anexă"; "článok"; "člen"; "artículo"; "sección"; "anexo"; "paragraf" |]

    let private keywordPattern (words: string[]) =
        words
        |> Array.distinct
        |> Array.sortByDescending (fun word -> word.Length)
        |> Array.map Text.RegularExpressions.Regex.Escape
        |> String.concat "|"

    let private legalOpener =
        Text.RegularExpressions.Regex(
            @"^\s*(?:(§+)\s*(\d+)|(" + keywordPattern rankOne + @")\.?\s+([0-9]+|[ivxlcdm]+)\b|(" + keywordPattern rankTwo + @")\.?\s+([0-9]+|[ivxlcdm]+)\b|(\d+(?:\.\d+)+)\s+\S)",
            Text.RegularExpressions.RegexOptions.IgnoreCase
            ||| Text.RegularExpressions.RegexOptions.CultureInvariant
            ||| Text.RegularExpressions.RegexOptions.Compiled)

    let private shortOpenerLimit = 96

    let private arrayOrEmpty (values: 'T[]) = if isNull values then [||] else values

    let private textOf (value: string) =
        if isNull value then "" else Unicode.nfc value

    let private languageOf (block: Block) =
        if not (Geometry.isNull block.TextContent) && not (String.IsNullOrWhiteSpace block.TextContent.Language) then
            block.TextContent.Language
        elif not (Geometry.isNull block.Provenance) && not (String.IsNullOrWhiteSpace block.Provenance.Language) then
            block.Provenance.Language
        else ""

    let private idOf (block: Block) (pageNumber: int) =
        if not (String.IsNullOrWhiteSpace block.Id) then block.Id
        else sprintf "p%d-o%d" pageNumber block.ReadingOrder

    let private scalarCount (text: string) = TextScan.CountScalars(text.AsSpan())

    /// Conservative token estimate from Unicode scalars. Two scalars count as one token.
    let estimateTokens (text: string) =
        let scalars = scalarCount (textOf text)
        if scalars <= 0 then 0
        else max 1 ((scalars + 1) / 2)

    let private contextOf (maxContextTokens: int) =
        if maxContextTokens <= 0 then defaultContext else maxContextTokens

    let private appendJoin (builder: StringBuilder) (value: string) =
        let text = textOf value |> fun t -> t.Trim()
        if text.Length > 0 then
            if builder.Length > 0 then builder.Append(' ') |> ignore
            builder.Append(text) |> ignore

    let private joinParts (parts: string[]) =
        let builder = StringBuilder()
        for part in parts do
            appendJoin builder part
        builder.ToString()

    let private joinLines (parts: string[]) =
        let builder = StringBuilder()
        for part in parts do
            let text = textOf part |> fun value -> value.Trim()
            if text.Length > 0 then
                if builder.Length > 0 then builder.Append('\n') |> ignore
                builder.Append(text) |> ignore
        builder.ToString()

    let private lineText (block: Block) =
        if not (Geometry.isNull block.TextContent) && not (isNull block.TextContent.Lines) && block.TextContent.Lines.Length > 1 then
            block.TextContent.Lines
            |> Array.choose (fun line -> if Geometry.isNull line then None else Some(textOf line.Text))
            |> joinParts
        else
            let direct = textOf block.Text
            if direct.Length > 0 then direct
            elif Geometry.isNull block.TextContent || isNull block.TextContent.Lines then ""
            else
                block.TextContent.Lines
                |> Array.choose (fun line -> if Geometry.isNull line then None else Some(textOf line.Text))
                |> joinParts

    let private pictureText (block: Block) =
        let interpretation = textOf block.Interpretation
        let alt =
            if Geometry.isNull block.Image then ""
            else textOf block.Image.AlternativeText
        let body = lineText block
        let parts =
            [| if interpretation.Length > 0 then interpretation
               if alt.Length > 0 && alt <> interpretation && alt <> body then alt
               if body.Length > 0 && body <> interpretation && body <> "embedded-image" && body <> "drawing" then body |]
        joinParts parts

    let private chartOverview (block: Block) =
        if Geometry.isNull block.Chart then lineText block
        else
            let chart = block.Chart
            let axes =
                [| if not (Geometry.isNull chart.XAxis) then textOf chart.XAxis.Title
                   if not (Geometry.isNull chart.YAxis) then textOf chart.YAxis.Title |]
            joinParts
                [| textOf chart.Title
                   textOf chart.ChartType
                   yield! axes
                   if not (isNull chart.Legend) then yield! chart.Legend
                   lineText block
                   textOf block.Interpretation |]

    let private seriesText (chart: ChartInfo) (series: ChartSeries) =
        let points =
            arrayOrEmpty series.Points
            |> Array.map (fun point ->
                let value =
                    if not (String.IsNullOrWhiteSpace point.Label) then point.Label
                    elif point.Y.HasValue then point.Y.Value.ToString(CultureInfo.InvariantCulture)
                    elif point.X.HasValue then point.X.Value.ToString(CultureInfo.InvariantCulture)
                    else ""
                let category = textOf point.Category
                if category.Length = 0 then value
                elif value.Length = 0 then category
                else category + "=" + value)
        let title = if Geometry.isNull chart then "" else textOf chart.Title
        joinParts [| title; textOf series.Name; yield! points |]

    let private nodeText (node: DiagramNode) = textOf node.Label

    let private edgeText (edge: DiagramEdge) =
        let arrow = if edge.Directed then "->" else "-"
        let label = textOf edge.Label
        let core = textOf edge.From + " " + arrow + " " + textOf edge.To
        if label.Length = 0 then core else core + ": " + label

    let private fieldText (field: FormField) =
        let label = textOf (if String.IsNullOrWhiteSpace field.Label then field.Name else field.Label)
        let value = textOf field.Value
        if label.Length = 0 then value
        elif value.Length = 0 then label
        else label + ": " + value

    let private cellId (tableId: string) (cell: TableCell) =
        sprintf "%s-r%dc%d" tableId cell.Row cell.Column

    let private overlaps (start: int) (span: int) (index: int) =
        index >= start && index < start + max 1 span

    let private headerLabels (cells: TableCell[]) (cell: TableCell) =
        if cell.IsHeader then [||]
        else
            let columnHeader =
                cells
                |> Array.tryFind (fun header ->
                    header.IsHeader
                    && header.Row < cell.Row
                    && overlaps header.Column header.ColumnSpan cell.Column)
            let rowHeader =
                cells
                |> Array.tryFind (fun header ->
                    header.IsHeader
                    && header.Column < cell.Column
                    && overlaps header.Row header.RowSpan cell.Row)
            [| match columnHeader with
               | Some header ->
                   let text = textOf header.Text
                   if text.Length > 0 then text
               | None -> ()
               match rowHeader with
               | Some header ->
                   let text = textOf header.Text
                   if text.Length > 0 && (match columnHeader with Some column -> textOf column.Text <> text | None -> true) then text
               | None -> () |]

    let private cellOwnText (cell: TableCell) =
        let direct = textOf cell.Text
        if direct.Length > 0 then direct
        else
            arrayOrEmpty cell.Content
            |> Array.filter (fun child ->
                not (Geometry.isNull child)
                && child.Type <> ElementType.Table
                && child.Type <> ElementType.OrderedList
                && child.Type <> ElementType.UnorderedList
                && child.Type <> ElementType.Form
                && child.Type <> ElementType.Picture
                && child.Type <> ElementType.Chart
                && child.Type <> ElementType.Diagram)
            |> Array.map lineText
            |> joinParts

    let private hasStructuredContent (blocks: Block[]) =
        arrayOrEmpty blocks
        |> Array.exists (fun child ->
            not (Geometry.isNull child)
            && (child.Type = ElementType.Table
                || child.Type = ElementType.OrderedList
                || child.Type = ElementType.UnorderedList
                || child.Type = ElementType.Form
                || child.Type = ElementType.Picture
                || child.Type = ElementType.Chart
                || child.Type = ElementType.Diagram
                || child.Type = ElementType.ListItem))

    let private defaultTexts (block: Block) = [| lineText block |]

    let private listTexts (block: Block) =
        if arrayOrEmpty block.Children |> Array.exists (fun c -> not (Geometry.isNull c) && c.Type = ElementType.ListItem) then [||]
        else [| lineText block |]

    let private tableTexts (block: Block) =
        if arrayOrEmpty block.Cells |> Array.exists (fun c -> not (Geometry.isNull c)) then [||]
        else [| lineText block |]

    let private formTexts (block: Block) =
        if not (Geometry.isNull block.Form) && arrayOrEmpty block.Form.Fields |> Array.exists (fun f -> not (Geometry.isNull f)) then
            arrayOrEmpty block.Form.Fields |> Array.map fieldText
        else [| lineText block |]

    let private messageTexts (block: Block) =
        if Geometry.isNull block.Message then [| lineText block |]
        else
            let party = textOf block.Message.Party
            let body = textOf block.Message.Body
            let stamp = textOf block.Message.Timestamp
            let text =
                if party.Length = 0 then body
                elif stamp.Length = 0 then party + ": " + body
                else party + " (" + stamp + "): " + body
            [| text |]

    let private chartTexts (block: Block) =
        if Geometry.isNull block.Chart || isNull block.Chart.Series || block.Chart.Series.Length = 0 then
            [| chartOverview block |]
        else
            [| chartOverview block
               yield! block.Chart.Series |> Array.map (seriesText block.Chart) |]

    let private diagramTexts (block: Block) =
        if Geometry.isNull block.Diagram then [| joinParts [| lineText block; textOf block.Interpretation |] |]
        else
            [| yield! arrayOrEmpty block.Diagram.Nodes |> Array.map nodeText
               yield! arrayOrEmpty block.Diagram.Edges |> Array.map edgeText
               textOf block.Interpretation |]

    let private defaultChildren (block: Block) = arrayOrEmpty block.Children

    let private tableChildren (block: Block) =
        [| yield! arrayOrEmpty block.Children
           for cell in arrayOrEmpty block.Cells do
               if not (Geometry.isNull cell) then
                   yield! arrayOrEmpty cell.Content |]

    let private formChildren (block: Block) =
        arrayOrEmpty block.Children
        |> Array.filter (fun child -> Geometry.isNull child || child.Type <> ElementType.FormField)

    let private listItemChildren (block: Block) =
        arrayOrEmpty block.Children
        |> Array.filter (fun child ->
            not (Geometry.isNull child)
            && (child.Type = ElementType.OrderedList
                || child.Type = ElementType.UnorderedList
                || child.Type = ElementType.Table
                || child.Type = ElementType.Form
                || child.Type = ElementType.Picture
                || child.Type = ElementType.Chart
                || child.Type = ElementType.Diagram
                || child.Type = ElementType.ListItem))

    let private textDispatch : (Block -> string[])[] =
        [| defaultTexts      // Paragraph
           defaultTexts      // Heading
           listTexts         // OrderedList
           listTexts         // UnorderedList
           defaultTexts      // ListItem
           defaultTexts      // Header
           defaultTexts      // Footer
           defaultTexts      // Caption
           defaultTexts      // Annotation
           tableTexts        // Table
           (fun block -> [| pictureText block |])
           chartTexts
           diagramTexts
           formTexts
           defaultTexts      // FormField
           defaultTexts      // Formula
           messageTexts |]

    let private childDispatch : (Block -> Block[])[] =
        [| defaultChildren   // Paragraph
           defaultChildren   // Heading
           defaultChildren   // OrderedList
           defaultChildren   // UnorderedList
           listItemChildren
           defaultChildren   // Header
           defaultChildren   // Footer
           defaultChildren   // Caption
           defaultChildren   // Annotation
           tableChildren
           defaultChildren   // Picture
           defaultChildren   // Chart
           defaultChildren   // Diagram
           formChildren
           defaultChildren   // FormField
           defaultChildren   // Formula
           defaultChildren |] // Message

    let private dispatchIndex (block: Block) =
        let index = int block.Type
        if index >= 0 && index < textDispatch.Length then index else 0

    /// Texts that belong to this element and are not delegated to children.
    let textsOf (block: Block) : string[] =
        if Geometry.isNull block then [||]
        else textDispatch[dispatchIndex block] block |> Array.filter (fun text -> not (String.IsNullOrWhiteSpace text))

    /// Child blocks that should be visited after this element.
    let childrenOf (block: Block) : Block[] =
        if Geometry.isNull block then [||]
        else childDispatch[dispatchIndex block] block

    /// One lexical site per structural text, without crossing element boundaries.
    type TextSite =
        { ElementId: string
          ParentId: string
          PageNumber: int
          ReadingOrder: int
          Language: string
          Text: string
          Block: Block }

    let rec private collectSites (pageNumber: int) (block: Block) (depth: int) (output: ResizeArray<TextSite>) =
        if depth <= maxDepth && not (Geometry.isNull block) then
            let language = languageOf block
            let add id parent text =
                let value = textOf text
                if not (String.IsNullOrWhiteSpace value) then
                    output.Add
                        { ElementId = id
                          ParentId = parent
                          PageNumber = pageNumber
                          ReadingOrder = block.ReadingOrder
                          Language = language
                          Text = value
                          Block = block }
            siteDispatch[dispatchIndex block] pageNumber block depth output add

    and private defaultSites pageNumber block depth output (add: string -> string -> string -> unit) =
        textsOf block |> Array.iter (fun text -> add (idOf block pageNumber) block.ParentId text)
        childrenOf block |> Array.iter (fun child -> collectSites pageNumber child (depth + 1) output)

    and private tableSites pageNumber block depth output (add: string -> string -> string -> unit) =
        if arrayOrEmpty block.Cells |> Array.exists (fun c -> not (Geometry.isNull c)) then
            let tableId = idOf block pageNumber
            for cell in arrayOrEmpty block.Cells do
                if not (Geometry.isNull cell) then
                    add (cellId tableId cell) tableId (cellOwnText cell)
                    arrayOrEmpty cell.Content |> Array.iter (fun child -> collectSites pageNumber child (depth + 1) output)
            arrayOrEmpty block.Children |> Array.iter (fun child -> collectSites pageNumber child (depth + 1) output)
        else
            defaultSites pageNumber block depth output add

    and private formSites pageNumber block depth output (add: string -> string -> string -> unit) =
        if not (Geometry.isNull block.Form) && arrayOrEmpty block.Form.Fields |> Array.exists (fun f -> not (Geometry.isNull f)) then
            let formId = idOf block pageNumber
            arrayOrEmpty block.Form.Fields
            |> Array.iteri (fun i field ->
                if not (Geometry.isNull field) then
                    let fieldId = if String.IsNullOrWhiteSpace field.Id then sprintf "%s-f%d" formId (i + 1) else field.Id
                    add fieldId formId (fieldText field))
            childrenOf block |> Array.iter (fun child -> collectSites pageNumber child (depth + 1) output)
        else
            defaultSites pageNumber block depth output add

    and private chartSites pageNumber block depth output (add: string -> string -> string -> unit) =
        let chartId = idOf block pageNumber
        add chartId block.ParentId (chartOverview block)
        if not (Geometry.isNull block.Chart) && not (isNull block.Chart.Series) then
            block.Chart.Series
            |> Array.iteri (fun i series ->
                if not (Geometry.isNull series) then
                    add (sprintf "%s-s%d" chartId (i + 1)) chartId (seriesText block.Chart series))
        childrenOf block |> Array.iter (fun child -> collectSites pageNumber child (depth + 1) output)

    and private diagramSites pageNumber block depth output (add: string -> string -> string -> unit) =
        let diagramId = idOf block pageNumber
        if Geometry.isNull block.Diagram then
            add diagramId block.ParentId (joinParts [| lineText block; textOf block.Interpretation |])
        else
            arrayOrEmpty block.Diagram.Nodes
            |> Array.iteri (fun i node ->
                if not (Geometry.isNull node) then
                    let nodeId = if String.IsNullOrWhiteSpace node.Id then sprintf "%s-n%d" diagramId (i + 1) else node.Id
                    add nodeId diagramId (nodeText node))
            arrayOrEmpty block.Diagram.Edges
            |> Array.iteri (fun i edge ->
                if not (Geometry.isNull edge) then
                    add (sprintf "%s-e%d" diagramId (i + 1)) diagramId (edgeText edge))
            add diagramId block.ParentId (textOf block.Interpretation)
        childrenOf block |> Array.iter (fun child -> collectSites pageNumber child (depth + 1) output)

    and private siteDispatch : (int -> Block -> int -> ResizeArray<TextSite> -> (string -> string -> string -> unit) -> unit)[] =
        [| defaultSites
           defaultSites
           defaultSites
           defaultSites
           defaultSites
           defaultSites
           defaultSites
           defaultSites
           defaultSites
           tableSites
           defaultSites
           chartSites
           diagramSites
           formSites
           defaultSites
           defaultSites
           defaultSites |]

    /// Collects structural texts for lexing and trigram generation.
    let sites (page: Page) : TextSite[] =
        if Geometry.isNull page || isNull page.Blocks then [||]
        else
            let output = ResizeArray<TextSite>()
            for block in page.Blocks do
                collectSites page.Number block 0 output
            output.ToArray()

    type private Atom =
        { Start: int
          Finish: int
          Protected: bool }

    let private inFormula (ranges: struct (int * int)[]) (index: int) =
        ranges
        |> Array.exists (fun struct (start, length) -> index >= start && index < start + length)

    let private isSentenceEnd (text: string) (ranges: struct (int * int)[]) (index: int) =
        if index < 0 || index >= text.Length then false
        elif inFormula ranges index then false
        else
            match text[index] with
            | '.' | '!' | '?' | '\u2026' | '\u037E' ->
                index + 1 >= text.Length || Char.IsWhiteSpace text[index + 1]
            | _ -> false

    let private splitLines (text: string) =
        let parts = ResizeArray<struct (int * int)>()
        let mutable start = 0
        let mutable i = 0
        while i < text.Length do
            if text[i] = '\r' || text[i] = '\n' then
                if i > start then parts.Add(struct (start, i))
                if text[i] = '\r' && i + 1 < text.Length && text[i + 1] = '\n' then i <- i + 1
                start <- i + 1
            i <- i + 1
        if start < text.Length then parts.Add(struct (start, text.Length))
        if parts.Count = 0 && text.Length > 0 then parts.Add(struct (0, text.Length))
        parts.ToArray()

    let private splitSentences (text: string) (ranges: struct (int * int)[]) (start: int) (finish: int) =
        let parts = ResizeArray<struct (int * int)>()
        let mutable cursor = start
        let mutable i = start
        while i < finish do
            if isSentenceEnd text ranges i then
                let mutable endAt = i + 1
                while endAt < finish && Char.IsWhiteSpace text[endAt] do
                    endAt <- endAt + 1
                parts.Add(struct (cursor, endAt))
                cursor <- endAt
                i <- endAt
            else
                i <- i + 1
        if cursor < finish then parts.Add(struct (cursor, finish))
        if parts.Count = 0 then [| struct (start, finish) |] else parts.ToArray()

    let private lexemeAtoms (text: string) (start: int) (finish: int) =
        let slice = text.Substring(start, finish - start)
        let tokens = TextScan.Tokenize slice
        if tokens.Length = 0 then [| { Start = start; Finish = finish; Protected = false } |]
        else
            tokens
            |> Array.map (fun token ->
                { Start = start + token.Start
                  Finish = start + token.Start + token.Length
                  Protected = token.Kind <> ScanKind.Word })

    let private graphemeAtoms (text: string) (start: int) (finish: int) =
        let slice = text.Substring(start, finish - start)
        let starts = TextScan.GraphemeStarts slice
        [| for i in 0 .. starts.Length - 2 do
            yield { Start = start + starts[i]; Finish = start + starts[i + 1]; Protected = false } |]

    let private countOf (counter: Func<string, int>) (text: string) =
        if isNull counter then estimateTokens text
        else
            let count = counter.Invoke text
            if count < 0 then estimateTokens text else count

    let private fits (counter: Func<string, int>) (text: string) (start: int) (finish: int) (budget: int) =
        countOf counter (text.Substring(start, max 0 (finish - start))) <= budget

    let rec private expand (counter: Func<string, int>) (text: string) (ranges: struct (int * int)[]) (start: int) (finish: int) (budget: int) (stage: int) : Atom[] =
        if finish <= start then [||]
        elif fits counter text start finish budget then [| { Start = start; Finish = finish; Protected = false } |]
        elif stage = 0 then
            splitLines (text.Substring(start, finish - start))
            |> Array.collect (fun struct (a, b) -> expand counter text ranges (start + a) (start + b) budget 1)
        elif stage = 1 then
            splitSentences text ranges start finish
            |> Array.collect (fun struct (a, b) -> expand counter text ranges a b budget 2)
        elif stage = 2 then
            let atoms = lexemeAtoms text start finish
            atoms
            |> Array.collect (fun atom ->
                if fits counter text atom.Start atom.Finish budget then [| atom |]
                else expand counter text ranges atom.Start atom.Finish budget 3)
        else
            graphemeAtoms text start finish

    let private pack (counter: Func<string, int>) (text: string) (atoms: Atom[]) (budget: int) =
        if atoms.Length = 0 then [||]
        else
            let parts = ResizeArray<struct (int * int)>()
            let mutable start = atoms[0].Start
            let mutable finish = atoms[0].Finish
            for i in 1 .. atoms.Length - 1 do
                let next = atoms[i]
                if fits counter text start next.Finish budget then
                    finish <- next.Finish
                else
                    parts.Add(struct (start, finish))
                    start <- next.Start
                    finish <- next.Finish
            parts.Add(struct (start, finish))
            parts.ToArray()

    let private insideFormula (ranges: struct (int * int)[]) (start: int) (finish: int) =
        ranges
        |> Array.exists (fun struct (formulaStart, formulaLength) ->
            start < formulaStart + formulaLength && finish > formulaStart && not (start <= formulaStart && finish >= formulaStart + formulaLength))

    let private splitText (counter: Func<string, int>) (text: string) (budget: int) =
        let value = textOf text
        if value.Length = 0 then [||]
        elif countOf counter value <= budget then [| struct (0, value.Length) |]
        else
            let ranges = FormulaScan.Find value
            let atoms = expand counter value ranges 0 value.Length budget 0
            let packed = pack counter value atoms budget
            packed
            |> Array.collect (fun struct (start, finish) ->
                if not (insideFormula ranges start finish) then [| struct (start, finish) |]
                else
                    let hit = ranges |> Array.find (fun struct (formulaStart, formulaLength) -> start < formulaStart + formulaLength && finish > formulaStart)
                    let struct (formulaStart, formulaLength) = hit
                    [| if start < formulaStart then struct (start, formulaStart)
                       struct (formulaStart, formulaStart + formulaLength)
                       if finish > formulaStart + formulaLength then struct (formulaStart + formulaLength, finish) |])
            |> Array.filter (fun struct (start, finish) -> finish > start)

    let private emit
        (pageNumber: int)
        (elementId: string)
        (parentId: string)
        (readingOrder: int)
        (kind: ElementType)
        (language: string)
        (source: string)
        (budget: int)
        (counter: Func<string, int>)
        (output: ResizeArray<EmbeddingUnit>)
        =
        let text = textOf source
        if not (String.IsNullOrWhiteSpace text) then
            let ranges = splitText counter text budget
            let count = ranges.Length
            for i in 0 .. count - 1 do
                let struct (start, finish) = ranges[i]
                let slice = text.Substring(start, finish - start).Trim()
                if slice.Length > 0 then
                    let leading = text.Substring(start, finish - start).Length - text.Substring(start, finish - start).TrimStart().Length
                    let actualStart = start + leading
                    output.Add
                        { Id = if count = 1 then elementId else sprintf "%s:%d" elementId i
                          ElementId = elementId
                          ParentId = if isNull parentId then "" else parentId
                          PageNumber = pageNumber
                          ReadingOrder = readingOrder
                          Kind = kind
                          PartIndex = i
                          PartCount = count
                          Language = language
                          Start = actualStart
                          Length = slice.Length
                          Text = slice
                          TokenEstimate = countOf counter slice
                          Vector = [||]
                          Dimensions = 0
                          Model = "" }

    type private Context =
        { PageNumber: int
          Budget: int
          Count: Func<string, int>
          Output: ResizeArray<EmbeddingUnit> }

    let rec private visit (ctx: Context) (block: Block) (depth: int) =
        if depth <= maxDepth && not (Geometry.isNull block) then
            let index = int block.Type
            if index >= 0 && index < builders.Length then builders[index] ctx block depth
            else emitText ctx block depth

    and private visitChildren (ctx: Context) (block: Block) (depth: int) =
        childrenOf block |> Array.iter (fun child -> visit ctx child (depth + 1))

    and private emitText (ctx: Context) (block: Block) (depth: int) =
        let text =
            if block.Type = ElementType.Message then
                match textsOf block with
                | [| value |] -> value
                | values -> joinParts values
            else lineText block
        emit ctx.PageNumber (idOf block ctx.PageNumber) block.ParentId block.ReadingOrder block.Type (languageOf block) text ctx.Budget ctx.Count ctx.Output
        visitChildren ctx block depth

    and private emitList (ctx: Context) (block: Block) (depth: int) =
        let items =
            arrayOrEmpty block.Children
            |> Array.filter (fun child -> not (Geometry.isNull child) && child.Type = ElementType.ListItem)
        if items.Length = 0 then emitText ctx block depth
        else items |> Array.iter (fun item -> visit ctx item (depth + 1))

    and private emitTable (ctx: Context) (block: Block) (depth: int) =
        let cells = arrayOrEmpty block.Cells
        if cells.Length = 0 then emitText ctx block depth
        else
            let tableId = idOf block ctx.PageNumber
            let language = languageOf block
            for cell in cells do
                if not (Geometry.isNull cell) then
                    let structured = hasStructuredContent cell.Content
                    let own = cellOwnText cell
                    if own.Length > 0 && not structured then
                        let labels = headerLabels cells cell
                        let withHeaders =
                            if labels.Length = 0 then own
                            else joinParts [| yield! labels; own |]
                        let text =
                            if countOf ctx.Count withHeaders <= ctx.Budget then withHeaders
                            else own
                        emit ctx.PageNumber (cellId tableId cell) tableId block.ReadingOrder ElementType.Table language text ctx.Budget ctx.Count ctx.Output
                    elif own.Length > 0 && structured then
                        emit ctx.PageNumber (cellId tableId cell) tableId block.ReadingOrder ElementType.Table language own ctx.Budget ctx.Count ctx.Output
                    arrayOrEmpty cell.Content |> Array.iter (fun child -> visit ctx child (depth + 1))
            arrayOrEmpty block.Children |> Array.iter (fun child -> visit ctx child (depth + 1))

    and private emitForm (ctx: Context) (block: Block) (depth: int) =
        let fields =
            if Geometry.isNull block.Form then [||]
            else arrayOrEmpty block.Form.Fields
        if fields.Length = 0 then emitText ctx block depth
        else
            let formId = idOf block ctx.PageNumber
            let language = languageOf block
            fields
            |> Array.iteri (fun i field ->
                if not (Geometry.isNull field) then
                    let fieldId =
                        if not (String.IsNullOrWhiteSpace field.Id) then field.Id
                        else sprintf "%s-f%d" formId (i + 1)
                    emit ctx.PageNumber fieldId formId block.ReadingOrder ElementType.FormField language (fieldText field) ctx.Budget ctx.Count ctx.Output)
            visitChildren ctx block depth

    and private emitPicture (ctx: Context) (block: Block) (depth: int) =
        emit ctx.PageNumber (idOf block ctx.PageNumber) block.ParentId block.ReadingOrder ElementType.Picture (languageOf block) (pictureText block) ctx.Budget ctx.Count ctx.Output
        visitChildren ctx block depth

    and private emitChart (ctx: Context) (block: Block) (depth: int) =
        let chartId = idOf block ctx.PageNumber
        let language = languageOf block
        emit ctx.PageNumber chartId block.ParentId block.ReadingOrder ElementType.Chart language (chartOverview block) ctx.Budget ctx.Count ctx.Output
        if not (Geometry.isNull block.Chart) && not (isNull block.Chart.Series) then
            block.Chart.Series
            |> Array.iteri (fun i series ->
                if not (Geometry.isNull series) then
                    emit ctx.PageNumber (sprintf "%s-s%d" chartId (i + 1)) chartId block.ReadingOrder ElementType.Chart language (seriesText block.Chart series) ctx.Budget ctx.Count ctx.Output)
        visitChildren ctx block depth

    and private emitDiagram (ctx: Context) (block: Block) (depth: int) =
        let diagramId = idOf block ctx.PageNumber
        let language = languageOf block
        if Geometry.isNull block.Diagram then
            emit ctx.PageNumber diagramId block.ParentId block.ReadingOrder ElementType.Diagram language (joinParts [| lineText block; textOf block.Interpretation |]) ctx.Budget ctx.Count ctx.Output
        else
            arrayOrEmpty block.Diagram.Nodes
            |> Array.iteri (fun i node ->
                if not (Geometry.isNull node) then
                    let nodeId = if String.IsNullOrWhiteSpace node.Id then sprintf "%s-n%d" diagramId (i + 1) else node.Id
                    emit ctx.PageNumber nodeId diagramId block.ReadingOrder ElementType.Diagram language (nodeText node) ctx.Budget ctx.Count ctx.Output)
            arrayOrEmpty block.Diagram.Edges
            |> Array.iteri (fun i edge ->
                if not (Geometry.isNull edge) then
                    emit ctx.PageNumber (sprintf "%s-e%d" diagramId (i + 1)) diagramId block.ReadingOrder ElementType.Diagram language (edgeText edge) ctx.Budget ctx.Count ctx.Output)
            let interpretation = textOf block.Interpretation
            if interpretation.Length > 0 then
                emit ctx.PageNumber diagramId block.ParentId block.ReadingOrder ElementType.Diagram language interpretation ctx.Budget ctx.Count ctx.Output
        visitChildren ctx block depth

    and private builders : (Context -> Block -> int -> unit)[] =
        [| emitText      // Paragraph
           emitText      // Heading
           emitList      // OrderedList
           emitList      // UnorderedList
           emitText      // ListItem
           emitText      // Header
           emitText      // Footer
           emitText      // Caption
           emitText      // Annotation
           emitTable     // Table
           emitPicture   // Picture
           emitChart     // Chart
           emitDiagram   // Diagram
           emitForm      // Form
           emitText      // FormField
           emitText      // Formula
           emitText |]   // Message

    let private headingLevel (block: Block) =
        if Geometry.isNull block.TextContent || block.TextContent.Level <= 0 then 1
        else block.TextContent.Level

    let private legalLevel (text: string) =
        let value = textOf text
        if value.Length = 0 then None
        else
            let lineEnd = value.IndexOfAny([| '\r'; '\n' |])
            let line = if lineEnd < 0 then value else value.Substring(0, lineEnd)
            let trimmed = line.Trim()
            if trimmed.Length = 0 || trimmed.Length > shortOpenerLimit then None
            else
                let matched = legalOpener.Match trimmed
                if not matched.Success then None
                elif matched.Groups[1].Success then Some 2
                elif matched.Groups[3].Success then Some 1
                elif matched.Groups[5].Success then Some 2
                elif matched.Groups[7].Success then
                    let dots = matched.Groups[7].Value |> Seq.filter ((=) '.') |> Seq.length
                    Some(2 + dots)
                else None

    let private emphasizedLevel (block: Block) =
        let text = lineText block |> fun value -> value.Trim()
        if text.Length = 0 || text.Length > shortOpenerLimit then None
        elif Geometry.isNull block.TextContent || isNull block.TextContent.Lines then None
        else
            let spans =
                block.TextContent.Lines
                |> Array.collect (fun line -> if Geometry.isNull line || isNull line.Spans then [||] else line.Spans)
                |> Array.filter (fun span -> not (Geometry.isNull span) && not (String.IsNullOrWhiteSpace span.Text))
            if spans.Length = 0 then None
            elif spans |> Array.forall (fun span -> not (Geometry.isNull span.Formatting) && (span.Formatting.Italic || span.Formatting.Underline)) then
                Some 2
            else None

    let private sigilLevel (text: string) =
        let value = textOf text
        if value.Length = 0 then None
        else
            let lineEnd = value.IndexOfAny([| '\r'; '\n' |])
            let line = (if lineEnd < 0 then value else value.Substring(0, lineEnd)).Trim()
            if line.Length = 0 || line.Length > shortOpenerLimit then None
            elif line.StartsWith("¶", StringComparison.Ordinal) then Some 2
            elif line.StartsWith("§", StringComparison.Ordinal) then Some 2
            else
                let matched =
                    Text.RegularExpressions.Regex.IsMatch(
                        line,
                        @"^(?:№|Nº|No\.|ss\.|s\.)\s*\d+",
                        Text.RegularExpressions.RegexOptions.IgnoreCase ||| Text.RegularExpressions.RegexOptions.CultureInvariant)
                if matched then Some 2 else None

    /// Heading level, or a legal article/section opener. Numbered clauses stay inside the current subsection.
    let private sectionLevel (block: Block) =
        if Geometry.isNull block then None
        elif block.Type = ElementType.Formula || block.Type = ElementType.ListItem then None
        elif block.Type = ElementType.Heading then Some(headingLevel block)
        elif block.Type = ElementType.Paragraph then
            match sigilLevel (lineText block) with
            | Some level -> Some level
            | None ->
                match legalLevel (lineText block) with
                | Some level -> Some level
                | None -> emphasizedLevel block
        else None

    let rec private collectSectionText (block: Block) (depth: int) (lines: ResizeArray<string>) =
        if depth <= maxDepth && not (Geometry.isNull block) then
            sectionDispatch[dispatchIndex block] block depth lines

    and private defaultSection (block: Block) (depth: int) (lines: ResizeArray<string>) =
        textsOf block |> Array.iter (fun text -> if not (String.IsNullOrWhiteSpace text) then lines.Add text)
        childrenOf block |> Array.iter (fun child -> collectSectionText child (depth + 1) lines)

    and private tableSection (block: Block) (depth: int) (lines: ResizeArray<string>) =
        if arrayOrEmpty block.Cells |> Array.exists (fun cell -> not (Geometry.isNull cell)) then
            for cell in arrayOrEmpty block.Cells do
                if not (Geometry.isNull cell) then
                    let own = cellOwnText cell
                    if own.Length > 0 then lines.Add own
                    arrayOrEmpty cell.Content |> Array.iter (fun child -> collectSectionText child (depth + 1) lines)
            arrayOrEmpty block.Children |> Array.iter (fun child -> collectSectionText child (depth + 1) lines)
        else
            defaultSection block depth lines

    and private formSection (block: Block) (depth: int) (lines: ResizeArray<string>) =
        if not (Geometry.isNull block.Form) then
            arrayOrEmpty block.Form.Fields
            |> Array.iter (fun field ->
                if not (Geometry.isNull field) then
                    let text = fieldText field
                    if text.Length > 0 then lines.Add text)
            childrenOf block |> Array.iter (fun child -> collectSectionText child (depth + 1) lines)
        else
            defaultSection block depth lines

    and private sectionDispatch : (Block -> int -> ResizeArray<string> -> unit)[] =
        [| defaultSection
           defaultSection
           defaultSection
           defaultSection
           defaultSection
           defaultSection
           defaultSection
           defaultSection
           defaultSection
           tableSection
           defaultSection
           defaultSection
           defaultSection
           formSection
           defaultSection
           defaultSection
           defaultSection |]

    let private sectionText (blocks: Block[]) =
        let lines = ResizeArray<string>()
        for block in blocks do
            collectSectionText block 0 lines
        joinLines (lines.ToArray())

    type private Placed =
        { PageNumber: int
          Block: Block }

    let private topLevel (pages: Page[]) =
        [| for page in pages do
            if not (Geometry.isNull page) && not (isNull page.Blocks) then
                for block in page.Blocks do
                    if not (Geometry.isNull block) then
                        yield { PageNumber = page.Number; Block = block } |]

    let private emitSections (counter: Func<string, int>) (maxContextTokens: int) (pages: Page[]) (output: ResizeArray<EmbeddingUnit>) =
        let placed = topLevel pages
        let mutable index = 0
        while index < placed.Length do
            match sectionLevel placed[index].Block with
            | None -> index <- index + 1
            | Some level ->
                let start = index
                index <- index + 1
                let openerIndent =
                    if Geometry.isNull placed[start].Block.TextContent then 0
                    else placed[start].Block.TextContent.IndentLevel
                while index < placed.Length
                      && placed[index].Block.Type <> ElementType.Message
                      && (match sectionLevel placed[index].Block with
                          | Some next when next <= level -> false
                          | _ ->
                              let next = placed[index].Block
                              let indent = if Geometry.isNull next.TextContent then 0 else next.TextContent.IndentLevel
                              let shallower = indent < openerIndent
                              let ends = shallower && (sectionLevel next).IsSome
                              not ends) do
                    index <- index + 1
                let members = placed[start .. index - 1]
                if members.Length > 1 then
                    let head = members[0]
                    let text = sectionText (members |> Array.map (fun item -> item.Block))
                    let id = idOf head.Block head.PageNumber
                    let before = output.Count
                    emit
                        head.PageNumber
                        id
                        head.Block.ParentId
                        head.Block.ReadingOrder
                        ElementType.Heading
                        (languageOf head.Block)
                        text
                        (contextOf maxContextTokens)
                        counter
                        output
                    for i in before .. output.Count - 1 do
                        let unit = output[i]
                        let unitId =
                            if unit.PartCount = 1 then id + ":section"
                            else sprintf "%s:section:%d" id unit.PartIndex
                        output[i] <- { unit with Id = unitId; ElementId = id }

    /// Builds one embedding unit per structural element on a page.
    /// A unit is split only when that element exceeds the embedding context limit,
    /// and then only on line, sentence, or lexeme boundaries.
    let buildWith (counter: Func<string, int>) (maxContextTokens: int) (page: Page) : EmbeddingUnit[] =
        if Geometry.isNull page || isNull page.Blocks then [||]
        else
            let output = ResizeArray<EmbeddingUnit>()
            let ctx =
                { PageNumber = page.Number
                  Budget = contextOf maxContextTokens
                  Count = counter
                  Output = output }
            for block in page.Blocks do
                visit ctx block 0
            output.ToArray()

    let build (maxContextTokens: int) (page: Page) : EmbeddingUnit[] =
        buildWith null maxContextTokens page

    /// Combines per-page element units, then adds one unit for each heading or legal subsection.
    let finishDocument (counter: Func<string, int>) (maxContextTokens: int) (pages: Page[]) (pageUnits: EmbeddingUnit[][]) : EmbeddingUnit[] =
        if isNull pages || pages.Length = 0 then [||]
        else
            let output = ResizeArray<EmbeddingUnit>()
            if not (isNull pageUnits) then
                for units in pageUnits do
                    if not (isNull units) then output.AddRange units
            emitSections counter maxContextTokens pages output
            output.ToArray()

    /// Builds element units for every page, then one unit for each heading or legal subsection.
    /// A subsection includes its heading and the following content up to the next heading of the same or higher rank,
    /// including content that continues on a later page.
    let buildDocumentWith (counter: Func<string, int>) (maxContextTokens: int) (pages: Page[]) : EmbeddingUnit[] =
        if isNull pages || pages.Length = 0 then [||]
        else finishDocument counter maxContextTokens pages (pages |> Array.map (buildWith counter maxContextTokens))

    let buildDocument (maxContextTokens: int) (pages: Page[]) : EmbeddingUnit[] =
        buildDocumentWith null maxContextTokens pages
