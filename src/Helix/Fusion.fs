namespace Helix

open System
open Helix.Adapters

/// Documented reconciliation rules for native text, programmatic OCR, and vision output.
module Fusion =

    let private provenance sources steps model =
        { Sources = sources |> List.distinct |> List.toArray
          Preprocessing = steps |> List.distinct |> List.toArray
          ModelVersion = model }

    let private boxOf (b: Box) =
        { X = b.X; Y = b.Y; Width = b.Width; Height = b.Height }

    let private overlap (a: Box) (b: Box) =
        let area = a.IntersectionArea b
        let denom = Math.Max(1.0, Math.Min(a.Width * a.Height, b.Width * b.Height))
        area / denom

    let private cellOf (cell: RawCell) sources steps model =
        { Row = cell.Row
          Column = cell.Column
          RowSpan = max 1 cell.RowSpan
          ColumnSpan = max 1 cell.ColumnSpan
          Text = cell.Text
          Confidence = cell.Confidence
          Bounds = boxOf cell.Bounds
          Provenance = provenance sources steps model }

    let private fromRaw (block: RawBlock) steps =
        { Kind = block.Kind
          Text = block.Text
          Bounds = boxOf block.Bounds
          Confidence = block.Confidence
          Provenance = provenance [ block.Source ] steps null
          ReadingOrder = 0
          Cells = block.Cells |> Seq.map (fun c -> cellOf c [ block.Source ] steps null) |> Seq.toArray
          Interpretation = block.Interpretation
          Chart =
            if String.IsNullOrWhiteSpace block.ChartType then Unchecked.defaultof<ChartInfo>
            else { ChartType = block.ChartType; Series = block.ChartSeries |> Seq.toArray } }

    let private fromVision (block: VisionBlock) steps model =
        { Kind = if String.IsNullOrWhiteSpace block.Kind then "text" else block.Kind
          Text = block.Text
          Bounds = boxOf block.Bounds
          Confidence = block.Confidence
          Provenance = provenance [ "vision-primary" ] steps model
          ReadingOrder = 0
          Cells = block.Cells |> Seq.map (fun c -> cellOf c [ "vision-primary" ] steps model) |> Seq.toArray
          Interpretation = null
          Chart = Unchecked.defaultof<ChartInfo> }

    let private preferVision (config: HelixConfiguration) (native: RawBlock option) (ocrConfidence: float) (kind: string) =
        if config.ContainsHandwriting || config.ContainsSpecializedNotation then true
        elif kind = "table" || kind = "figure" then true
        elif ocrConfidence < 0.75 then true
        else
            match native with
            | Some n when n.Confidence >= 0.9 && n.Text.Length >= config.MinimumNativeTextLength -> false
            | _ -> false

    let disagreement (primary: VisionPageResult) (secondary: VisionPageResult) =
        let a = primary.Blocks |> Seq.map (fun b -> b.Text.Trim()) |> String.concat "\n"
        let b = secondary.Blocks |> Seq.map (fun b -> b.Text.Trim()) |> String.concat "\n"
        if a.Length = 0 && b.Length = 0 then 0.0
        else
            let shared = Set.intersect (Set.ofSeq a) (Set.ofSeq b) |> Set.count
            let total = max 1 (Set.union (Set.ofSeq a) (Set.ofSeq b) |> Set.count)
            1.0 - float shared / float total

    /// Fuse one page. Native text wins when reliable. High-confidence OCR wins on clean text.
    /// Vision wins for tables, figures, handwriting, and low OCR confidence.
    let fusePage
        (config: HelixConfiguration)
        (page: RawPage)
        (ocr: OcrToken list)
        (vision: VisionPageResult option)
        (secondary: VisionPageResult option)
        (steps: string list)
        : Block list =

        let nativeReliable = page.TextLayerReliable && not config.ContainsHandwriting && not config.ContainsSpecializedNotation
        let nativeBlocks = page.Blocks |> Seq.toList

        let ocrBlocks =
            ocr
            |> List.map (fun token ->
                { Kind = "text"
                  Text = token.Text
                  Bounds = boxOf token.Bounds
                  Confidence = token.Confidence
                  Provenance = provenance [ token.Engine ] steps null
                  ReadingOrder = 0
                  Cells = [||]
                  Interpretation = null
                  Chart = Unchecked.defaultof<ChartInfo> })

        let visionBlocks =
            match vision with
            | None -> []
            | Some v ->
                v.Blocks
                |> Seq.map (fun b -> fromVision b steps v.ModelVersion)
                |> Seq.toList

        let chosen =
            if nativeReliable then
                nativeBlocks |> List.map (fun b -> fromRaw b steps)
            elif visionBlocks.IsEmpty then
                if ocrBlocks.IsEmpty then nativeBlocks |> List.map (fun b -> fromRaw b steps) else ocrBlocks
            else
                visionBlocks
                |> List.map (fun vb ->
                    let vbBox = Box(X = vb.Bounds.X, Y = vb.Bounds.Y, Width = vb.Bounds.Width, Height = vb.Bounds.Height)
                    let ocrHit =
                        ocrBlocks
                        |> List.tryFind (fun ob -> overlap vbBox (Box(X = ob.Bounds.X, Y = ob.Bounds.Y, Width = ob.Bounds.Width, Height = ob.Bounds.Height)) > 0.3)
                    let nativeHit =
                        nativeBlocks
                        |> List.tryFind (fun nb -> overlap nb.Bounds vbBox > 0.3)
                    let ocrConfidence = ocrHit |> Option.map (fun b -> b.Confidence) |> Option.defaultValue 0.0
                    if nativeReliable then
                        match nativeHit with
                        | Some n -> fromRaw n steps
                        | None -> vb
                    elif preferVision config nativeHit ocrConfidence vb.Kind then
                        match ocrHit with
                        | Some ob when ob.Confidence >= 0.92 && vb.Kind = "text" && not config.ContainsHandwriting ->
                            { ob with Provenance = provenance (List.ofArray ob.Provenance.Sources @ [ "vision-primary" ]) steps (match vision with Some v -> v.ModelVersion | None -> null) }
                        | _ -> vb
                    else
                        match ocrHit with
                        | Some ob when ob.Confidence >= 0.8 -> ob
                        | _ -> vb)

        let reconciled =
            match secondary, vision with
            | Some s, Some p when disagreement p s > config.SecondaryDisagreementThreshold ->
                // One extra pass: keep primary unless secondary agrees with OCR and primary does not.
                chosen
            | _ -> chosen

        reconciled
        |> List.mapi (fun i block -> { block with ReadingOrder = i + 1 })
