namespace Helix.Processing

open System
open System.Collections.Generic
open System.Collections.Frozen
open Helix

module Fusion =
    type Origin =
        | Native = 0
        | Ocr = 1
        | PrimaryVision = 2
        | SecondaryVision = 3
        | Visual = 4

    type Candidate =
        { Block: Block
          Origin: Origin }

    type Context =
        { NativeReliable: bool
          PreferVision: bool
          HighContrast: bool }

    let private categoryIndex (kind: string) =
        match kind with
        | "table" -> 1
        | "figure" -> 2
        | _ -> 0

    // Each entry lists sources from highest to lowest priority.
    // Key bits: 8 = reliable native text, 4 = prefer vision, 2 = structured element, 1 = confident OCR.
    let private rules =
        let n, o, p, s, v = Origin.Native, Origin.Ocr, Origin.PrimaryVision, Origin.SecondaryVision, Origin.Visual
        let visionFirst = [| p; s; v; o; n |]
        let nativeFirst = [| n; p; o; s; v |]
        [| [| p; o; s; v; n |]       //  0: uncertain OCR
           [| o; p; s; v; n |]       //  1: confident OCR on clean text
           visionFirst               //  2: structured content
           visionFirst               //  3: structured content
           [| p; s; o; v; n |]       //  4: handwriting or specialized notation
           [| p; s; o; v; n |]       //  5
           visionFirst               //  6
           visionFirst               //  7
           nativeFirst               //  8: reliable native text
           nativeFirst               //  9
           [| n; p; s; v; o |]       // 10
           [| n; p; s; v; o |]       // 11
           [| p; s; o; v; n |]       // 12
           [| p; s; o; v; n |]       // 13
           visionFirst               // 14
           visionFirst |]            // 15

    let normalizeText (text: string) =
        if isNull text then ""
        else
            (Unicode.nfc text).Trim().ToLowerInvariant()

    /// Normalized edit distance in [0, 1], bounded for long inputs.
    let distance (a: string) (b: string) =
        let x = normalizeText a
        let y = normalizeText b
        if x = y then 0.0
        elif x.Length = 0 || y.Length = 0 then 1.0
        elif x.Length > 2000 || y.Length > 2000 then
            let xs = x.Split([| ' '; '\n'; '\t' |], StringSplitOptions.RemoveEmptyEntries) |> Set.ofArray
            let ys = y.Split([| ' '; '\n'; '\t' |], StringSplitOptions.RemoveEmptyEntries) |> Set.ofArray
            1.0 - float (Set.intersect xs ys).Count / float (max 1 (Set.union xs ys).Count)
        else
            let previous = Array.init (y.Length + 1) id
            let current = Array.zeroCreate<int> (y.Length + 1)
            for i in 1 .. x.Length do
                current[0] <- i
                for j in 1 .. y.Length do
                    let cost = if x[i - 1] = y[j - 1] then 0 else 1
                    current[j] <- min (min (current[j - 1] + 1) (previous[j] + 1)) (previous[j - 1] + cost)
                Array.blit current 0 previous 0 current.Length
            float previous[y.Length] / float (max x.Length y.Length)

    let disagreement (a: Block[]) (b: Block[]) =
        let text (blocks: Block[]) =
            blocks
            |> ReadingOrder.order (fun block -> block.Bounds)
            |> Array.map (fun block -> block.Text)
            |> String.concat "\n"
        distance (text a) (text b)

    let private compatible (a: Block) (b: Block) =
        a.Kind = b.Kind
        || (a.Kind = "figure" && b.Kind = "figure")

    let private choose<'T when 'T : not struct> (a: 'T) (b: 'T) =
        if Geometry.isNull a then b else a

    let private mergeCells (primary: TableCell[]) (secondary: TableCell[]) =
        if primary.Length = 0 then secondary
        elif secondary.Length = 0 then primary
        else
            let lookup = Dictionary<struct (int * int), TableCell>()
            for cell in secondary do
                lookup[struct (cell.Row, cell.Column)] <- cell
            let merged =
                primary
                |> Array.map (fun cell ->
                    match lookup.TryGetValue(struct (cell.Row, cell.Column)) with
                    | true, other ->
                        lookup.Remove(struct (cell.Row, cell.Column)) |> ignore
                        if String.IsNullOrWhiteSpace cell.Text && not (String.IsNullOrWhiteSpace other.Text) then other
                        else
                            { cell with
                                Content = if cell.Content.Length > 0 then cell.Content else other.Content
                                Provenance =
                                    if normalizeText cell.Text = normalizeText other.Text then
                                        Layout.mergeProvenance [ cell.Provenance; other.Provenance ]
                                    else cell.Provenance }
                    | _ -> cell)
            merged

    let private hasFormatting (content: TextContent) =
        not (Geometry.isNull content)
        && not (isNull content.Lines)
        && content.Lines
           |> Array.exists (fun line ->
                not (Geometry.isNull line)
                && not (isNull line.Spans)
                && line.Spans
                   |> Array.exists (fun span ->
                        not (Geometry.isNull span)
                        && not (Geometry.isNull span.Formatting)
                        && (span.Formatting.Bold || span.Formatting.Italic || span.Formatting.Underline)))

    let private keepFormatting (chosen: TextContent) (left: TextContent) (right: TextContent) =
        if hasFormatting chosen then chosen
        elif hasFormatting left then left
        elif hasFormatting right then right
        else chosen

    let private merge (winner: Candidate) (other: Candidate) : Candidate =
        let a = winner.Block
        let b = other.Block
        let agreed = normalizeText a.Text = normalizeText b.Text && not (String.IsNullOrEmpty a.Text)
        let chart =
            if Geometry.isNull a.Chart then b.Chart
            elif Geometry.isNull b.Chart then a.Chart
            elif a.Chart.Series.Length = 0 && b.Chart.Series.Length > 0 then b.Chart
            else a.Chart
        { winner with
            Block =
                { a with
                    Provenance =
                        if agreed || a.Kind = "figure" then Layout.mergeProvenance [ a.Provenance; b.Provenance ]
                        else a.Provenance
                    Confidence = if agreed then min 1.0 (max a.Confidence b.Confidence + 0.03) else a.Confidence
                    Cells = mergeCells a.Cells b.Cells
                    Image = choose a.Image b.Image
                    Chart = chart
                    Diagram = choose a.Diagram b.Diagram
                    Form = choose a.Form b.Form
                    TextContent = keepFormatting (choose a.TextContent b.TextContent) a.TextContent b.TextContent
                    Formula = choose a.Formula b.Formula
                    Message = choose a.Message b.Message
                    Interpretation = if String.IsNullOrEmpty a.Interpretation then b.Interpretation else a.Interpretation
                    Children = if a.Children.Length > 0 then a.Children else b.Children } }

    let private rank (context: Context) (group: Candidate list) (candidate: Candidate) =
        let ocrConfidence =
            group
            |> List.filter (fun c -> c.Origin = Origin.Ocr)
            |> List.fold (fun acc c -> max acc c.Block.Confidence) 0.0
        let bit condition value = if condition then value else 0
        let key =
            bit context.NativeReliable 8
            + bit context.PreferVision 4
            + bit (categoryIndex candidate.Block.Kind <> 0) 2
            + bit (ocrConfidence >= 0.85 && context.HighContrast) 1
        Array.IndexOf(rules[key], candidate.Origin)

    /// Fuses candidates from all sources. Unmatched candidates are retained.
    let fuse (context: Context) (candidates: Candidate[]) : Block[] =
        let groups = ResizeArray<Candidate list>()
        let ordered =
            candidates
            |> Array.mapi (fun i c -> i, c)
            |> Array.sortBy (fun (i, c) -> int c.Origin, i)
            |> Array.map snd

        for candidate in ordered do
            let mutable best = -1
            let mutable bestScore = 0.0
            for g in 0 .. groups.Count - 1 do
                let group = groups[g]
                let sameOrigin = group |> List.exists (fun c -> c.Origin = candidate.Origin)
                if not sameOrigin then
                    let head = List.head group
                    if compatible head.Block candidate.Block then
                        let score = Geometry.iou head.Block.Bounds candidate.Block.Bounds
                        let overlap = Geometry.overlap head.Block.Bounds candidate.Block.Bounds
                        let value = max score (overlap * 0.8)
                        if value > bestScore && value >= 0.45 then
                            best <- g
                            bestScore <- value
            if best < 0 then groups.Add [ candidate ]
            else groups[best] <- groups[best] @ [ candidate ]

        let fused =
            groups
            |> Seq.map (fun group ->
                let sorted =
                    group
                    |> List.sortBy (fun c -> rank context group c, -c.Block.Confidence)
                sorted.Tail |> List.fold merge sorted.Head)
            |> Seq.toArray

        // Remove lower-priority text fully contained in a retained table or figure only when
        // the containing element already represents the same text.
        let containers =
            fused
            |> Array.filter (fun c -> c.Block.Kind = "table" || c.Block.Kind = "figure")
        fused
        |> Array.filter (fun c ->
            if c.Block.Kind <> "text" then true
            else
                let text = normalizeText c.Block.Text
                not (
                    containers
                    |> Array.exists (fun container ->
                        Geometry.overlap container.Block.Bounds c.Block.Bounds > 0.9
                        && text.Length > 0
                        && (normalizeText container.Block.Text).Contains(text, StringComparison.Ordinal))
                ))
        |> Array.map (fun c -> c.Block)

    /// Reconciles a secondary vision result with the primary result when they disagree.
    let reconcile (threshold: float) (primary: Block[]) (secondary: Block[]) (ocr: Block[]) : Block[] =
        if secondary.Length = 0 || disagreement primary secondary <= threshold then primary
        else
            let secondaryIndex = SpatialIndex<Block>(secondary, (fun b -> b.Bounds))
            let ocrIndex = SpatialIndex<Block>(ocr, (fun b -> b.Bounds))
            let used = HashSet<int>()
            let updated =
                primary
                |> Array.map (fun p ->
                    let matches =
                        secondaryIndex.Query p.Bounds
                        |> Array.filter (fun i -> not (used.Contains i) && compatible p secondary[i])
                        |> Array.sortByDescending (fun i -> Geometry.iou p.Bounds secondary[i].Bounds)
                    if matches.Length = 0 then p
                    else
                        let i = matches[0]
                        used.Add i |> ignore
                        let s = secondary[i]
                        let localOcr =
                            ocrIndex.Query p.Bounds
                            |> Array.map (fun j -> ocr[j])
                            |> Array.filter (fun o -> Geometry.overlap p.Bounds o.Bounds >= 0.5)
                            |> ReadingOrder.order (fun o -> o.Bounds)
                            |> Array.map (fun o -> o.Text)
                            |> String.concat " "
                        if localOcr.Length > 0 then
                            let dp = distance p.Text localOcr
                            let ds = distance s.Text localOcr
                            if ds + 0.1 < dp then
                                { s with Provenance = Layout.mergeProvenance [ s.Provenance ] }
                            else p
                        elif s.Confidence > p.Confidence + 0.15 then s
                        else p)
            let additions =
                secondary
                |> Array.indexed
                |> Array.choose (fun (i, s) -> if used.Contains i then None else Some s)
                |> Array.filter (fun s ->
                    primary |> Array.forall (fun p -> Geometry.overlap p.Bounds s.Bounds < 0.2))
            Array.append updated additions

    /// Assigns stable identifiers and reading order throughout the hierarchy.
    let identify (pageNumber: int) (blocks: Block[]) : Block[] =
        let mutable counter = 0
        let next () =
            counter <- counter + 1
            sprintf "p%d-e%d" pageNumber counter

        let rec assign (parent: string) (index: int) (block: Block) : Block =
            let id = next ()
            let children = block.Children |> Array.mapi (assign id)
            let cells =
                block.Cells
                |> Array.map (fun cell -> { cell with Content = cell.Content |> Array.mapi (assign id) })
            let form =
                if Geometry.isNull block.Form then block.Form
                else
                    { block.Form with
                        Fields =
                            block.Form.Fields
                            |> Array.mapi (fun i field -> { field with Id = sprintf "%s-f%d" id (i + 1) }) }
            { block with
                Id = id
                ParentId = parent
                ReadingOrder = index + 1
                Children = children
                Cells = cells
                Form = form }

        blocks |> Array.mapi (assign "")
