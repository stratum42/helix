namespace Helix.Processing

open System
open Helix

/// Assigns indent levels from block positions when an extractor did not already set one.
module Structure =
    let private step = 18.0

    let private textBlocks (blocks: Block[]) =
        blocks
        |> Array.filter (fun block ->
            not (Geometry.isNull block)
            && not (Geometry.isNull block.TextContent)
            && block.Bounds.Width > 0.0)

    let private bodyMargin (blocks: Block[]) =
        let edges =
            textBlocks blocks
            |> Array.map (fun block -> Math.Round(block.Bounds.X, 0))
        if edges.Length = 0 then 0.0
        else
            edges
            |> Array.countBy id
            |> Array.maxBy snd
            |> fst

    let rec private withIndent (block: Block) (margin: float) =
        if Geometry.isNull block then block
        else
            let content =
                if Geometry.isNull block.TextContent then block.TextContent
                elif block.TextContent.IndentLevel > 0 then block.TextContent
                else
                    let offset = block.Bounds.X - margin
                    let level = if offset < step * 0.6 then 0 else max 1 (int (Math.Round(offset / step)))
                    { block.TextContent with IndentLevel = level }
            { block with
                TextContent = content
                Children = if isNull block.Children then [||] else block.Children |> Array.map (fun child -> withIndent child margin)
                Cells =
                    if isNull block.Cells then [||]
                    else
                        block.Cells
                        |> Array.map (fun cell ->
                            { cell with Content = if isNull cell.Content then [||] else cell.Content |> Array.map (fun child -> withIndent child margin) }) }

    /// Fills IndentLevel from the page body margin. Existing non-zero levels are kept.
    let assignIndent (blocks: Block[]) : Block[] =
        if isNull blocks || blocks.Length = 0 then [||]
        else
            let margin = bodyMargin blocks
            blocks |> Array.map (fun block -> withIndent block margin)
