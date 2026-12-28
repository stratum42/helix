namespace Helix.Processing

open System
open Helix
open Helix.Adapters.Language

/// Character trigrams over Unicode scalars, scoped to one structural unit.
module Trigrams =
    let private maxPerPage = 1_000_000

    let private lowered (text: string) =
        let normalized = Unicode.nfc text
        if normalized.Length = 0 then ""
        else normalized.ToLowerInvariant()

    let private addSite (site: StructuralUnits.TextSite) (output: ResizeArray<Trigram>) (remaining: int byref) =
        if remaining > 0 then
            let text = lowered site.Text
            let scalars = TextScan.CountScalars(text.AsSpan())
            if scalars >= 3 then
                let starts = Array.zeroCreate<int> scalars
                let filled = TextScan.FillScalarStarts(text.AsSpan(), starts.AsSpan())
                if filled >= 3 then
                    let limit = filled - 2
                    let mutable i = 0
                    while i < limit && remaining > 0 do
                        let start = starts[i]
                        let finish = if i + 3 < filled then starts[i + 3] else text.Length
                        if start >= 0 && finish > start && finish <= text.Length then
                            output.Add
                                { ElementId = site.ElementId
                                  PageNumber = site.PageNumber
                                  ReadingOrder = site.ReadingOrder
                                  Value = text.Substring(start, finish - start)
                                  Start = start }
                            remaining <- remaining - 1
                        i <- i + 1

    /// Generates NFC lowercase trigrams that never cross structural-unit boundaries.
    let generate (page: Page) : Trigram[] =
        if Geometry.isNull page then [||]
        else
            let sites = StructuralUnits.sites page
            let mutable estimate = 0L
            for site in sites do
                let scalars = TextScan.CountScalars((lowered site.Text).AsSpan())
                if scalars >= 3 then
                    let add = int64 (scalars - 2)
                    if estimate > Int64.MaxValue - add then
                        estimate <- int64 maxPerPage
                    else
                        estimate <- estimate + add
            let capacity = int (min (int64 maxPerPage) (max 0L estimate))
            let output = ResizeArray<Trigram>(capacity)
            let mutable remaining = min maxPerPage capacity
            if remaining < 0 then remaining <- 0
            for site in sites do
                addSite site output &remaining
            output.ToArray()
