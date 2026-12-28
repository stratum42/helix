namespace Helix

open System
open Helix.Adapters

/// Deterministic reading-order recovery. Columns are split on a vertical gap,
/// then each column is ordered top-to-bottom and left-to-right.
module ReadingOrder =

    let private midX (block: RawBlock) = block.Bounds.X + block.Bounds.Width / 2.0

    let order (pageWidth: float) (blocks: RawBlock list) : RawBlock list =
        if blocks.Length <= 1 then
            blocks
        else
            let centers = blocks |> List.map midX |> List.sort
            let mutable split = None
            let mutable widest = pageWidth * 0.08
            for i in 0 .. centers.Length - 2 do
                let gap = centers[i + 1] - centers[i]
                if gap > widest then
                    widest <- gap
                    split <- Some ((centers[i] + centers[i + 1]) / 2.0)

            match split with
            | None ->
                blocks
                |> List.sortBy (fun b -> Math.Round(b.Bounds.Y, 1), Math.Round(b.Bounds.X, 1), b.Text)
            | Some x ->
                let left, right = blocks |> List.partition (fun b -> midX b < x)
                let leftOrdered =
                    left |> List.sortBy (fun b -> Math.Round(b.Bounds.Y, 1), Math.Round(b.Bounds.X, 1), b.Text)
                let rightOrdered =
                    right |> List.sortBy (fun b -> Math.Round(b.Bounds.Y, 1), Math.Round(b.Bounds.X, 1), b.Text)
                leftOrdered @ rightOrdered
