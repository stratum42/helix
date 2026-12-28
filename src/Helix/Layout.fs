namespace Helix.Processing

open System
open System.Collections.Generic
open System.Text.RegularExpressions
open Helix
open Helix.Adapters.Contracts

module Layout =
    type Segment =
        { Tokens: RecognizedToken[]
          Bounds: BoundingBox
          Text: string
          Confidence: float }

    let private median (values: float[]) =
        if values.Length = 0 then 0.0
        else
            let sorted = Array.sort values
            sorted[sorted.Length / 2]

    let provenance (token: RecognizedToken) (steps: string[]) : Provenance =
        { Sources = [| token.Engine |]
          Preprocessing = steps
          ModelVersion = token.ModelVersion
          Contributions = [| { Source = token.Engine; Preprocessing = steps; ModelVersion = token.ModelVersion } |]
          Language = ""
          Notes = [||] }

    let mergeProvenance (values: seq<Provenance>) : Provenance =
        let items = values |> Seq.filter (fun p -> not (Geometry.isNull p)) |> Seq.toArray
        if items.Length = 0 then Elements.source "unknown"
        else
            let contributions =
                items
                |> Array.collect (fun p -> if isNull p.Contributions then [||] else p.Contributions)
                |> Array.distinct
            { Sources = items |> Array.collect (fun p -> p.Sources) |> Array.distinct
              Preprocessing = items |> Array.collect (fun p -> p.Preprocessing) |> Array.distinct
              ModelVersion =
                items
                |> Array.map (fun p -> p.ModelVersion)
                |> Array.tryFind (String.IsNullOrEmpty >> not)
                |> Option.defaultValue ""
              Contributions = contributions
              Language =
                items
                |> Array.map (fun p -> p.Language)
                |> Array.tryFind (String.IsNullOrEmpty >> not)
                |> Option.defaultValue ""
              Notes = items |> Array.collect (fun p -> if isNull p.Notes then [||] else p.Notes) |> Array.distinct }

    let plainFormatting : TextFormatting =
        { Bold = false; Italic = false; Underline = false; FontName = ""; FontSize = 0.0 }

    /// Groups tokens into lines, splitting a line wherever a wide horizontal gap indicates columns.
    let segments (tokens: RecognizedToken[]) : Segment[] =
        let sorted =
            tokens
            |> Array.filter (fun t -> not (String.IsNullOrWhiteSpace t.Text))
            |> Array.sortBy (fun t -> t.Bounds.Y + t.Bounds.Height / 2.0, t.Bounds.X)
        let rows = ResizeArray<ResizeArray<RecognizedToken>>()
        for token in sorted do
            let _, cy = Geometry.center token.Bounds
            let mutable target = -1
            let mutable index = rows.Count - 1
            while index >= 0 && target < 0 do
                let first = rows[index][0]
                let _, fy = Geometry.center first.Bounds
                if abs (cy - fy) <= max first.Bounds.Height token.Bounds.Height * 0.5 then
                    target <- index
                elif cy - fy > max 40.0 (token.Bounds.Height * 3.0) then
                    index <- -1
                index <- index - 1
            if target < 0 then
                let row = ResizeArray<RecognizedToken>()
                row.Add token
                rows.Add row
            else
                rows[target].Add token

        let output = ResizeArray<Segment>()
        for row in rows do
            let ordered = row |> Seq.sortBy (fun t -> t.Bounds.X) |> Seq.toArray
            let mutable current = ResizeArray<RecognizedToken>()
            let flush () =
                if current.Count > 0 then
                    let values = current.ToArray()
                    output.Add
                        { Tokens = values
                          Bounds = Geometry.union (values |> Seq.map (fun t -> t.Bounds))
                          Text = values |> Array.map (fun t -> t.Text) |> String.concat " "
                          Confidence = values |> Array.averageBy (fun t -> t.Confidence) }
                    current <- ResizeArray<RecognizedToken>()
            for token in ordered do
                if current.Count > 0 then
                    let previous = current[current.Count - 1]
                    let gap = token.Bounds.X - previous.Bounds.Right
                    if gap > max 12.0 (max previous.Bounds.Height token.Bounds.Height * 1.8) then
                        flush ()
                current.Add token
            flush ()
        output.ToArray()

    let lineOf (segment: Segment) (steps: string[]) : TextLine =
        { Text = segment.Text
          Bounds = segment.Bounds
          Confidence = segment.Confidence
          Spans =
            segment.Tokens
            |> Array.map (fun t ->
                { Text = t.Text
                  Bounds = t.Bounds
                  Confidence = t.Confidence
                  Provenance = provenance t steps
                  Formatting = plainFormatting }) }

    let private bullet = Regex(@"^\s*([•●▪◦‣\-–*]|\(?\d{1,3}[.)]|\(?[A-Za-z][.)])\s+", RegexOptions.Compiled)
    let private numbered = Regex(@"^\s*\(?\d{1,3}[.)]\s+", RegexOptions.Compiled)
    let private fieldPattern = Regex(@"^\s*([^:]{1,60}?)\s*:\s*(.*)$", RegexOptions.Compiled)
    let private checkboxPattern = Regex(@"^\s*(\[ \]|\[x\]|\[X\]|☐|☑|☒|□|■)\s*(.*)$", RegexOptions.Compiled)

    let textBlock (lines: TextLine[]) (kind: ElementType) (level: int) : Block =
        let p = mergeProvenance (lines |> Seq.collect (fun l -> l.Spans) |> Seq.map (fun s -> s.Provenance))
        let text = lines |> Array.map (fun l -> l.Text) |> String.concat "\n"
        let confidence = if lines.Length = 0 then 0.0 else lines |> Array.averageBy (fun l -> l.Confidence)
        { Elements.create kind text (Geometry.union (lines |> Seq.map (fun l -> l.Bounds))) confidence p with
            TextContent = { Level = level; Language = p.Language; IsHandwritten = false; Lines = lines } }

    /// Detects borderless tables from consecutive rows whose segments align in at least two columns.
    let private borderlessTables (items: Segment[]) : (Block * Set<int>)[] =
        let rows =
            items
            |> Array.mapi (fun i s -> i, s)
            |> Array.sortBy (fun (_, s) -> s.Bounds.Y, s.Bounds.X)

        let grouped = ResizeArray<ResizeArray<int * Segment>>()
        for entry in rows do
            let s = snd entry
            let _, cy = Geometry.center s.Bounds
            let mutable found = -1
            if grouped.Count > 0 then
                let last = grouped[grouped.Count - 1]
                let first = snd last[0]
                let _, fy = Geometry.center first.Bounds
                if abs (cy - fy) <= max first.Bounds.Height s.Bounds.Height * 0.6 then
                    found <- grouped.Count - 1
            if found < 0 then
                let row = ResizeArray<int * Segment>()
                row.Add entry
                grouped.Add row
            else
                grouped[found].Add entry

        let result = ResizeArray<Block * Set<int>>()
        let mutable start = 0
        while start < grouped.Count do
            if grouped[start].Count < 2 then
                start <- start + 1
            else
                let initialColumns = grouped[start] |> Seq.map (fun (_, s) -> s.Bounds.X) |> Seq.sort |> Seq.toArray
                let columns = ResizeArray<float>(initialColumns)
                let tolerance = max 8.0 ((snd grouped.[start].[0]).Bounds.Height * 1.5)
                let mutable finish = start + 1
                let mutable continueScan = true
                while finish < grouped.Count && continueScan do
                    let row = grouped[finish]
                    let previousBottom = grouped[finish - 1] |> Seq.map (fun (_, s) -> s.Bounds.Bottom) |> Seq.max
                    let top = row |> Seq.map (fun (_, s) -> s.Bounds.Y) |> Seq.min
                    let height = row |> Seq.map (fun (_, s) -> s.Bounds.Height) |> Seq.max
                    let aligned =
                        row
                        |> Seq.forall (fun (_, s) -> columns |> Seq.exists (fun c -> abs (c - s.Bounds.X) <= tolerance))
                    if row.Count >= 2 && aligned && top - previousBottom <= max 20.0 (height * 2.5) then
                        finish <- finish + 1
                    else
                        continueScan <- false

                if finish - start >= 2 then
                    let selected = [| for r in start .. finish - 1 -> grouped[r] |> Seq.sortBy (fun (_, s) -> s.Bounds.X) |> Seq.toArray |]
                    // Two long, prose-like columns are more likely independent text columns.
                    let prose =
                        selected
                        |> Array.forall (fun row -> row |> Array.forall (fun (_, s) -> s.Tokens.Length >= 7))
                    if not prose then
                        let cells =
                            selected
                            |> Array.mapi (fun r row ->
                                row
                                |> Array.map (fun (_, s) ->
                                    let mutable best = 0
                                    for c in 1 .. columns.Count - 1 do
                                        if abs (columns[c] - s.Bounds.X) < abs (columns[best] - s.Bounds.X) then
                                            best <- c
                                    let line = lineOf s [||]
                                    let p = mergeProvenance (line.Spans |> Seq.map (fun x -> x.Provenance))
                                    { Row = r
                                      Column = best
                                      RowSpan = 1
                                      ColumnSpan = 1
                                      IsHeader = r = 0
                                      Text = s.Text
                                      Confidence = s.Confidence
                                      Bounds = s.Bounds
                                      Provenance = p
                                      Content = [| textBlock [| line |] ElementType.Paragraph 0 |] }))
                            |> Array.concat
                        let bounds = Geometry.union (cells |> Seq.map (fun c -> c.Bounds))
                        let p = mergeProvenance (cells |> Seq.map (fun c -> c.Provenance))
                        let text =
                            cells
                            |> Array.groupBy (fun c -> c.Row)
                            |> Array.map (fun (_, row) -> row |> Array.map (fun c -> c.Text) |> String.concat "\t")
                            |> String.concat "\n"
                        let table =
                            { Elements.create ElementType.Table text bounds (cells |> Array.averageBy (fun c -> c.Confidence)) p with
                                Cells = cells }
                        result.Add(table, selected |> Array.collect id |> Array.map fst |> Set.ofArray)
                    start <- finish
                else
                    start <- start + 1
        result.ToArray()

    let private cluster (values: float[]) (tolerance: float) =
        let sorted = Array.sort values
        let result = ResizeArray<float>()
        for v in sorted do
            if result.Count = 0 || abs (v - result[result.Count - 1]) > tolerance then
                result.Add v
            else
                result[result.Count - 1] <- (result[result.Count - 1] + v) / 2.0
        result.ToArray()

    /// Builds tables from detected horizontal and vertical ruling lines.
    let ruledTables (tokens: RecognizedToken[]) (horizontal: BoundingBox[]) (vertical: BoundingBox[]) (steps: string[]) =
        let consumed = HashSet<int>()
        let tables = ResizeArray<Block>()
        let usedHorizontal = HashSet<int>()

        for h in 0 .. horizontal.Length - 1 do
            if not (usedHorizontal.Contains h) then
                let seed = horizontal[h]
                let related =
                    [| for i in h .. horizontal.Length - 1 do
                        let line = horizontal[i]
                        if not (usedHorizontal.Contains i)
                           && abs (line.X - seed.X) <= max 12.0 (seed.Width * 0.08)
                           && abs (line.Right - seed.Right) <= max 12.0 (seed.Width * 0.08) then
                            yield i |]
                if related.Length >= 2 then
                    // Split into vertically connected groups using the vertical lines.
                    let ys = related |> Array.map (fun i -> horizontal[i].Y + horizontal[i].Height / 2.0) |> fun values -> cluster values 4.0
                    let top, bottom = Array.min ys, Array.max ys
                    let vs =
                        vertical
                        |> Array.filter (fun v ->
                            let x = v.X + v.Width / 2.0
                            x >= seed.X - 8.0 && x <= seed.Right + 8.0 && v.Bottom >= top && v.Y <= bottom)
                    let xs = vs |> Array.map (fun v -> v.X + v.Width / 2.0) |> fun values -> cluster values 4.0
                    if xs.Length >= 2 then
                        for i in related do usedHorizontal.Add i |> ignore
                        let cells = ResizeArray<TableCell>()
                        let occupied = HashSet<struct (int * int)>()
                        let hasVerticalBoundary x y0 y1 =
                            vs
                            |> Array.exists (fun v ->
                                abs (v.X + v.Width / 2.0 - x) <= 6.0
                                && v.Y <= y0 + 6.0
                                && v.Bottom >= y1 - 6.0)
                        let hasHorizontalBoundary y x0 x1 =
                            related
                            |> Array.exists (fun i ->
                                let line = horizontal[i]
                                abs (line.Y + line.Height / 2.0 - y) <= 6.0
                                && line.X <= x0 + 6.0
                                && line.Right >= x1 - 6.0)

                        for r in 0 .. ys.Length - 2 do
                            for c in 0 .. xs.Length - 2 do
                                if not (occupied.Contains(struct (r, c))) then
                                    let mutable cs = 1
                                    while c + cs < xs.Length - 1
                                          && not (hasVerticalBoundary xs[c + cs] ys[r] ys[r + 1]) do
                                        cs <- cs + 1
                                    let mutable rs = 1
                                    while r + rs < ys.Length - 1
                                          && not (hasHorizontalBoundary ys[r + rs] xs[c] xs[c + cs])
                                          && not (occupied.Contains(struct (r + rs, c))) do
                                        rs <- rs + 1
                                    for rr in r .. r + rs - 1 do
                                        for cc in c .. c + cs - 1 do
                                            occupied.Add(struct (rr, cc)) |> ignore
                                    let bounds = BoundingBox.FromEdges(xs[c], ys[r], xs[c + cs], ys[r + rs])
                                    let inside =
                                        [| for i in 0 .. tokens.Length - 1 do
                                            if not (consumed.Contains i) && Geometry.containsCenter bounds tokens[i].Bounds then
                                                consumed.Add i |> ignore
                                                yield tokens[i] |]
                                    let lines = segments inside |> Array.map (fun s -> lineOf s steps)
                                    let p =
                                        if inside.Length = 0 then Elements.source "layout-ruling"
                                        else mergeProvenance (inside |> Seq.map (fun t -> provenance t steps))
                                    let text = lines |> Array.map (fun l -> l.Text) |> String.concat "\n"
                                    cells.Add
                                        { Row = r
                                          Column = c
                                          RowSpan = rs
                                          ColumnSpan = cs
                                          IsHeader = r = 0
                                          Text = text
                                          Confidence = if inside.Length = 0 then 0.8 else inside |> Array.averageBy (fun t -> t.Confidence)
                                          Bounds = bounds
                                          Provenance = p
                                          Content = if lines.Length = 0 then [||] else [| textBlock lines ElementType.Paragraph 0 |] }
                        let array = cells.ToArray()
                        let bounds = BoundingBox.FromEdges(xs[0], ys[0], xs[xs.Length - 1], ys[ys.Length - 1])
                        let text =
                            array
                            |> Array.groupBy (fun c -> c.Row)
                            |> Array.map (fun (_, row) -> row |> Array.map (fun c -> c.Text) |> String.concat "\t")
                            |> String.concat "\n"
                        tables.Add
                            { Elements.create
                                  ElementType.Table
                                  text
                                  bounds
                                  (if array.Length = 0 then 0.0 else array |> Array.averageBy (fun c -> c.Confidence))
                                  (mergeProvenance (array |> Seq.map (fun c -> c.Provenance))) with
                                Cells = array }
        tables.ToArray(), consumed

    let private tryField (line: TextLine) : FormField option =
        let check = checkboxPattern.Match line.Text
        let p = mergeProvenance (line.Spans |> Seq.map (fun s -> s.Provenance))
        if check.Success then
            let mark = check.Groups[1].Value
            let selected = mark = "[x]" || mark = "[X]" || mark = "☑" || mark = "☒" || mark = "■"
            Some
                { Id = ""
                  Name = check.Groups[2].Value.Trim()
                  Label = check.Groups[2].Value.Trim()
                  FieldType = FormFieldType.Checkbox
                  Value = if selected then "true" else "false"
                  Options = [||]
                  Selected = Nullable selected
                  IsEmpty = false
                  Bounds = line.Bounds
                  LabelBounds = line.Bounds
                  Confidence = line.Confidence
                  Provenance = p }
        else
            let field = fieldPattern.Match line.Text
            if field.Success && not (field.Groups[1].Value.Contains "://") then
                let label = field.Groups[1].Value.Trim()
                let value = field.Groups[2].Value.Trim().Trim('_').Trim()
                Some
                    { Id = ""
                      Name = label
                      Label = label
                      FieldType = FormFieldType.Text
                      Value = value
                      Options = [||]
                      Selected = Nullable()
                      IsEmpty = String.IsNullOrWhiteSpace value
                      Bounds = line.Bounds
                      LabelBounds = line.Bounds
                      Confidence = line.Confidence
                      Provenance = p }
            else None

    /// Converts recognized tokens into paragraphs, headings, lists, tables, and visual forms.
    let fromTokens (tokens: RecognizedToken[]) (horizontal: BoundingBox[]) (vertical: BoundingBox[]) (steps: string[]) : Block[] =
        let ruled, consumed = ruledTables tokens horizontal vertical steps
        let remaining = tokens |> Array.indexed |> Array.choose (fun (i, t) -> if consumed.Contains i then None else Some t)
        let parts = segments remaining
        let borderless = borderlessTables parts
        let tableIndices = borderless |> Array.fold (fun acc (_, indices) -> Set.union acc indices) Set.empty

        let applySteps (block: Block) =
            let rec fix (b: Block) =
                let update (p: Provenance) =
                    { p with
                        Preprocessing = steps
                        Contributions = p.Contributions |> Array.map (fun c -> { c with Preprocessing = steps }) }
                { b with
                    Provenance = update b.Provenance
                    Cells =
                        b.Cells
                        |> Array.map (fun c -> { c with Provenance = update c.Provenance; Content = c.Content |> Array.map fix })
                    TextContent =
                        if Geometry.isNull b.TextContent then b.TextContent
                        else
                            { b.TextContent with
                                Lines =
                                    b.TextContent.Lines
                                    |> Array.map (fun l ->
                                        { l with Spans = l.Spans |> Array.map (fun s -> { s with Provenance = update s.Provenance }) }) } }
            fix block

        let textParts = parts |> Array.indexed |> Array.choose (fun (i, s) -> if tableIndices.Contains i then None else Some s)
        let ordered = ReadingOrder.order (fun (s: Segment) -> s.Bounds) textParts
        let typicalHeight = median (textParts |> Array.map (fun s -> s.Bounds.Height))
        let output = ResizeArray<Block>()
        output.AddRange ruled
        for table, _ in borderless do
            output.Add(applySteps table)

        let fields = ordered |> Array.map (fun s -> tryField (lineOf s steps))
        let fieldCount = fields |> Array.sumBy (function Some _ -> 1 | None -> 0)
        let formFields = ResizeArray<FormField>()
        let mutable paragraph = ResizeArray<TextLine>()
        let mutable paragraphKind = ElementType.Paragraph

        let flush () =
            if paragraph.Count > 0 then
                let lines = paragraph.ToArray()
                let level =
                    if paragraphKind = ElementType.Heading then
                        if lines[0].Bounds.Height >= typicalHeight * 2.0 then 1 else 2
                    else 0
                output.Add(textBlock lines paragraphKind level)
                paragraph <- ResizeArray<TextLine>()

        for i in 0 .. ordered.Length - 1 do
            let segment = ordered[i]
            let line = lineOf segment steps
            match fields[i] with
            | Some field when fieldCount >= 2 ->
                flush ()
                formFields.Add field
            | _ ->
                let kind =
                    if bullet.IsMatch segment.Text then ElementType.ListItem
                    elif typicalHeight > 0.0 && segment.Bounds.Height >= typicalHeight * 1.45 && segment.Tokens.Length <= 14 then
                        ElementType.Heading
                    else ElementType.Paragraph

                let joinable =
                    paragraph.Count > 0
                    && kind = ElementType.Paragraph
                    && paragraphKind = ElementType.Paragraph
                    && (let previous = paragraph[paragraph.Count - 1]
                        let gap = line.Bounds.Y - previous.Bounds.Bottom
                        gap >= -previous.Bounds.Height * 0.3
                        && gap <= max previous.Bounds.Height line.Bounds.Height * 0.8
                        && abs (line.Bounds.X - previous.Bounds.X) <= max 12.0 (line.Bounds.Height * 1.5))
                if not joinable then
                    flush ()
                    paragraphKind <- kind
                paragraph.Add line
        flush ()

        if formFields.Count > 0 then
            let values = formFields.ToArray()
            let bounds = Geometry.union (values |> Seq.map (fun f -> f.Bounds))
            let text = values |> Array.map (fun f -> f.Label + ": " + f.Value) |> String.concat "\n"
            output.Add
                { Elements.create
                      ElementType.Form
                      text
                      bounds
                      (values |> Array.averageBy (fun f -> f.Confidence))
                      (mergeProvenance (values |> Seq.map (fun f -> f.Provenance))) with
                    Form = { Name = ""; Fields = values } }

        // Group consecutive list items into list elements while preserving their order.
        let sorted = ReadingOrder.order (fun (b: Block) -> b.Bounds) (output.ToArray())
        let grouped = ResizeArray<Block>()
        let mutable i = 0
        while i < sorted.Length do
            if sorted[i].Type = ElementType.ListItem then
                let items = ResizeArray<Block>()
                while i < sorted.Length && sorted[i].Type = ElementType.ListItem do
                    items.Add sorted[i]
                    i <- i + 1
                let values = items.ToArray()
                let kind = if numbered.IsMatch values[0].Text then ElementType.OrderedList else ElementType.UnorderedList
                grouped.Add
                    { Elements.create
                          kind
                          (values |> Array.map (fun b -> b.Text) |> String.concat "\n")
                          (Geometry.union (values |> Seq.map (fun b -> b.Bounds)))
                          (values |> Array.averageBy (fun b -> b.Confidence))
                          (mergeProvenance (values |> Seq.map (fun b -> b.Provenance))) with
                        Children = values }
            else
                grouped.Add sorted[i]
                i <- i + 1
        grouped.ToArray()
