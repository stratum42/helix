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

    let private formulaSegments (text: string) =
        let ranges = FormulaScan.Find text
        if ranges.Length = 0 then [| 0, text.Length |]
        else
            let parts = ResizeArray<int * int>()
            let mutable cursor = 0
            for formulaStart, formulaLength in ranges do
                if formulaStart > cursor then parts.Add(cursor, formulaStart - cursor)
                parts.Add(formulaStart, formulaLength)
                cursor <- formulaStart + formulaLength
            if cursor < text.Length then parts.Add(cursor, text.Length - cursor)
            parts.ToArray()

    let private addSite (site: StructuralUnits.TextSite) (output: ResizeArray<Trigram>) (remaining: int byref) =
        if remaining > 0 then
            let text = lowered site.Text
            for start, length in formulaSegments text do
                let slice = text.Substring(start, length)
                let scalars = TextScan.CountScalars(slice.AsSpan())
                if scalars >= 3 then
                    let starts = Array.zeroCreate<int> scalars
                    let filled = TextScan.FillScalarStarts(slice.AsSpan(), starts.AsSpan())
                    if filled >= 3 then
                        let limit = filled - 2
                        let mutable i = 0
                        while i < limit && remaining > 0 do
                            let local = starts[i]
                            let finish = if i + 3 < filled then starts[i + 3] else slice.Length
                            if local >= 0 && finish > local && finish <= slice.Length then
                                output.Add
                                    { ElementId = site.ElementId
                                      PageNumber = site.PageNumber
                                      ReadingOrder = site.ReadingOrder
                                      Value = slice.Substring(local, finish - local)
                                      Start = start + local }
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
