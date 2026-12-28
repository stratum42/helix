namespace Helix.Processing

open System
open System.Collections.Generic
open Helix
open Helix.Adapters.Contracts

module Geometry =
    let isNull (value: 'T) = obj.ReferenceEquals(value, null)

    let union (boxes: seq<BoundingBox>) =
        use e = boxes.GetEnumerator()
        if not (e.MoveNext()) then BoundingBox.Empty
        else
            let mutable result = e.Current
            while e.MoveNext() do
                result <- result.Union e.Current
            result

    let overlap (a: BoundingBox) (b: BoundingBox) =
        let smaller = min a.Area b.Area
        if smaller <= 0.0 then 0.0 else (a.Intersection b).Area / smaller

    let iou (a: BoundingBox) (b: BoundingBox) =
        let intersection = (a.Intersection b).Area
        let total = a.Area + b.Area - intersection
        if total <= 0.0 then 0.0 else intersection / total

    let center (b: BoundingBox) = b.X + b.Width / 2.0, b.Y + b.Height / 2.0

    let containsCenter (outer: BoundingBox) (inner: BoundingBox) =
        let x, y = center inner
        x >= outer.X && x <= outer.Right && y >= outer.Y && y <= outer.Bottom

    let finite (b: BoundingBox) =
        Double.IsFinite b.X && Double.IsFinite b.Y && Double.IsFinite b.Width && Double.IsFinite b.Height
        && b.Width >= 0.0 && b.Height >= 0.0

    let clamp (width: float) (height: float) (b: BoundingBox) =
        let b = if finite b then b else BoundingBox.Empty
        let l = Math.Clamp(b.X, 0.0, width)
        let t = Math.Clamp(b.Y, 0.0, height)
        let r = Math.Clamp(b.Right, l, width)
        let bottom = Math.Clamp(b.Bottom, t, height)
        BoundingBox.FromEdges(l, t, r, bottom)

    let rec mapBlock (map: BoundingBox -> BoundingBox) (block: Block) : Block =
        let textContent =
            if isNull block.TextContent then block.TextContent
            else
                { block.TextContent with
                    Lines =
                        block.TextContent.Lines
                        |> Array.map (fun line ->
                            { line with
                                Bounds = map line.Bounds
                                Spans = line.Spans |> Array.map (fun span -> { span with Bounds = map span.Bounds }) }) }
        let chart =
            if isNull block.Chart then block.Chart
            else
                { block.Chart with
                    Series =
                        block.Chart.Series
                        |> Array.map (fun series ->
                            { series with Points = series.Points |> Array.map (fun p -> { p with Bounds = map p.Bounds }) }) }
        let diagram =
            if isNull block.Diagram then block.Diagram
            else { block.Diagram with Nodes = block.Diagram.Nodes |> Array.map (fun n -> { n with Bounds = map n.Bounds }) }
        let formula =
            if isNull block.Formula then block.Formula
            else { block.Formula with Bounds = map block.Formula.Bounds }
        let form =
            if isNull block.Form then block.Form
            else
                { block.Form with
                    Fields =
                        block.Form.Fields
                        |> Array.map (fun f -> { f with Bounds = map f.Bounds; LabelBounds = map f.LabelBounds }) }
        { block with
            Bounds = map block.Bounds
            TextContent = textContent
            Chart = chart
            Diagram = diagram
            Form = form
            Formula = formula
            Message = block.Message
            Children = block.Children |> Array.map (mapBlock map)
            Cells =
                block.Cells
                |> Array.map (fun cell ->
                    { cell with Bounds = map cell.Bounds; Content = cell.Content |> Array.map (mapBlock map) }) }

    let transform (t: Transform) (block: Block) = mapBlock (fun b -> t.Map b) block

    let rec descendants (block: Block) : seq<Block> =
        seq {
            yield block
            for child in block.Children do
                yield! descendants child
            for cell in block.Cells do
                for child in cell.Content do
                    yield! descendants child
        }

/// Uniform grid index for bounding-box overlap queries.
type SpatialIndex<'T>(items: 'T[], bounds: 'T -> BoundingBox, ?cellSize: float) =
    let size = defaultArg cellSize 64.0
    let cells = Dictionary<struct (int * int), ResizeArray<int>>()
    let key (v: float) = int (Math.Floor(v / size))

    let range (b: BoundingBox) =
        let x0 = key b.X
        let x1 = key (max b.X b.Right)
        let y0 = key b.Y
        let y1 = key (max b.Y b.Bottom)
        x0, x1, y0, y1

    let large = ResizeArray<int>()

    do
        for i in 0 .. items.Length - 1 do
            let x0, x1, y0, y1 = range (bounds items[i])
            if int64 (x1 - x0 + 1) * int64 (y1 - y0 + 1) > 4096L then
                large.Add i
            else
                for x in x0 .. x1 do
                    for y in y0 .. y1 do
                        let k = struct (x, y)
                        match cells.TryGetValue k with
                        | true, list -> list.Add i
                        | _ ->
                            let list = ResizeArray<int>()
                            list.Add i
                            cells[k] <- list

    member _.Query(b: BoundingBox) : int[] =
        let found = SortedSet<int>(large)
        let x0, x1, y0, y1 = range b
        if int64 (x1 - x0 + 1) * int64 (y1 - y0 + 1) > 4096L then
            for i in 0 .. items.Length - 1 do
                found.Add i |> ignore
        else
            for x in x0 .. x1 do
                for y in y0 .. y1 do
                    match cells.TryGetValue(struct (x, y)) with
                    | true, list -> for i in list do found.Add i |> ignore
                    | _ -> ()
        found
        |> Seq.filter (fun i ->
            let other = bounds items[i]
            other.X <= b.Right && other.Right >= b.X && other.Y <= b.Bottom && other.Bottom >= b.Y)
        |> Seq.toArray

module ReadingOrder =
    let private topLeft (b: BoundingBox) = b.Y, b.X

    /// Recursive XY-cut. Horizontal whitespace separates bands first when it spans the region;
    /// otherwise vertical gutters separate columns.
    let order (bounds: 'T -> BoundingBox) (items: 'T array) : 'T array =
        let indexed = items |> Array.mapi (fun i item -> i, item)

        let split (selectStart: BoundingBox -> float) (selectEnd: BoundingBox -> float) (minimumGap: float) (group: (int * 'T)[]) =
            let sorted = group |> Array.sortBy (fun (i, item) -> selectStart (bounds item), i)
            let mutable bestGap = minimumGap
            let mutable bestIndex = -1
            let mutable reach = selectEnd (bounds (snd sorted[0]))
            for i in 1 .. sorted.Length - 1 do
                let b = bounds (snd sorted[i])
                let gap = selectStart b - reach
                if gap > bestGap then
                    bestGap <- gap
                    bestIndex <- i
                reach <- max reach (selectEnd b)
            if bestIndex < 0 then ValueNone
            else ValueSome(sorted[.. bestIndex - 1], sorted[bestIndex..])

        let rec visit (group: (int * 'T)[]) : (int * 'T)[] =
            if group.Length <= 1 then group
            else
                let heights = group |> Array.map (fun (_, item) -> (bounds item).Height) |> Array.sort
                let median = max 1.0 heights[heights.Length / 2]
                let vertical = split (fun b -> b.X) (fun b -> b.Right) (max 8.0 (median * 1.2)) group
                match vertical with
                | ValueSome(left, right) -> Array.append (visit left) (visit right)
                | ValueNone ->
                    match split (fun b -> b.Y) (fun b -> b.Bottom) (max 2.0 (median * 0.35)) group with
                    | ValueSome(top, bottom) -> Array.append (visit top) (visit bottom)
                    | ValueNone ->
                        group
                        |> Array.sortBy (fun (i, item) ->
                            let y, x = topLeft (bounds item)
                            Math.Round(y / max 1.0 (median * 0.5)), x, i)

        // Full-width elements divide the page into horizontal bands before columns are detected.
        if indexed.Length = 0 then [||]
        else
            let all = Geometry.union (items |> Seq.map bounds)
            let spanning =
                indexed
                |> Array.filter (fun (_, item) -> (bounds item).Width >= all.Width * 0.75)
                |> Array.sortBy (fun (i, item) -> (bounds item).Y, i)

            if spanning.Length = 0 || spanning.Length = indexed.Length then
                visit indexed |> Array.map snd
            else
                let spanningIds = HashSet<int>(spanning |> Array.map fst)
                let bands = Array.init (spanning.Length * 2 + 1) (fun _ -> ResizeArray<int * 'T>())
                for index in 0 .. spanning.Length - 1 do
                    bands[index * 2 + 1].Add spanning[index]
                for entry in indexed do
                    if not (spanningIds.Contains(fst entry)) then
                        let _, cy = Geometry.center (bounds (snd entry))
                        let mutable band = 0
                        let mutable placed = false
                        for index in 0 .. spanning.Length - 1 do
                            if not placed then
                                let _, sy = Geometry.center (bounds (snd spanning[index]))
                                if cy < sy then
                                    band <- index * 2
                                    placed <- true
                        if not placed then band <- spanning.Length * 2
                        bands[band].Add entry
                bands |> Array.collect (fun band -> visit (band.ToArray())) |> Array.map snd
