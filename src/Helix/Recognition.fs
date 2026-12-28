namespace Helix.Processing

open System
open System.Collections.Generic
open System.Collections.Immutable
open System.Text
open System.Text.RegularExpressions
open Helix
open Helix.Adapters.Contracts
open Helix.Adapters.Language

module Recognition =
    let private protectedToken =
        Regex(@"^(.*\d.*|[^@\s]+@[^@\s]+\.[^@\s]+|https?://.*|www\..*)$", RegexOptions.Compiled ||| RegexOptions.IgnoreCase)

    let private splitPunctuation (text: string) =
        let value = text.Normalize(NormalizationForm.FormC)
        let mutable start = 0
        let mutable finish = value.Length
        while start < finish && not (Char.IsLetterOrDigit value[start]) do
            start <- start + 1
        while finish > start && not (Char.IsLetterOrDigit value[finish - 1]) do
            finish <- finish - 1
        value.Substring(0, start), value.Substring(start, finish - start), value.Substring(finish)

    let private preserveCase (original: string) (replacement: string) =
        if original.Length = 0 || replacement.Length = 0 then replacement
        elif original.Length > 1 && original = original.ToUpperInvariant() then replacement.ToUpperInvariant()
        elif Char.IsUpper original[0] then
            string (Char.ToUpperInvariant replacement[0]) + replacement.Substring(1)
        else replacement

    /// Selects the OCR scripts required by the caller's language configuration.
    let scripts (config: HelixConfiguration) (lexicon: ILexicon) =
        if config.Languages.Length = 0 then [| OcrScript.Latin |]
        else config.Languages |> Array.map lexicon.ScriptOf |> Array.distinct

    let annotate (lexicon: ILexicon) (config: HelixConfiguration) (block: Block) =
        let words =
            block.Text.Split([| ' '; '\n'; '\t' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.map (fun w -> let _, core, _ = splitPunctuation w in core)
            |> Array.filter (fun w -> w.Length > 0)
        let language =
            if config.Languages.Length = 1 then config.Languages[0]
            elif words.Length = 0 then ""
            else lexicon.DetectLanguage words
        if Geometry.isNull block.TextContent then
            { block with Provenance = { block.Provenance with Language = language } }
        else
            { block with
                Provenance = { block.Provenance with Language = language }
                TextContent = { block.TextContent with Language = language } }

    /// Combines OCR hypotheses from color masks by aligning tokens spatially and scoring dictionary evidence.
    let disambiguate (lexicon: ILexicon) (config: HelixConfiguration) (hypotheses: OcrHypothesis[]) : RecognizedToken[] * Map<int, string> =
        let groups = ResizeArray<ResizeArray<RecognizedToken * string>>()
        for hypothesis in hypotheses do
            for token in hypothesis.Tokens do
                let mutable best = -1
                let mutable bestScore = 0.0
                for i in 0 .. groups.Count - 1 do
                    let anchor, _ = groups[i][0]
                    let score = Geometry.iou anchor.Bounds token.Bounds
                    if score > bestScore then
                        best <- i
                        bestScore <- score
                if best >= 0 && bestScore >= 0.35 then
                    groups[best].Add(token, hypothesis.Variant)
                else
                    let group = ResizeArray<RecognizedToken * string>()
                    group.Add(token, hypothesis.Variant)
                    groups.Add group

        let allWords =
            groups
            |> Seq.map (fun g -> let _, core, _ = splitPunctuation (fst g[0]).Text in core)
            |> Seq.toArray
        let language =
            if config.Languages.Length = 1 then config.Languages[0]
            elif allWords.Length = 0 then ""
            else lexicon.DetectLanguage allWords
        let candidatesLanguages =
            if config.Languages.Length > 0 then config.Languages
            elif String.IsNullOrEmpty language then [||]
            else [| language |]

        let known (word: string) =
            candidatesLanguages |> Array.exists (fun lang -> lexicon.Contains(lang, word))

        let notes = Dictionary<int, string>()
        let result =
            groups
            |> Seq.mapi (fun index group ->
                let entries = group.ToArray()
                let scored =
                    entries
                    |> Array.groupBy (fun (t, _) -> t.Text.Normalize(NormalizationForm.FormC))
                    |> Array.map (fun (text, same) ->
                        let best = same |> Array.maxBy (fun (t, _) -> t.Confidence) |> fst
                        let _, core, _ = splitPunctuation text
                        let dictionaryScore = if core.Length > 0 && known core then 1.0 else 0.0
                        let agreement = float same.Length / float entries.Length
                        best, dictionaryScore * 1.5 + best.Confidence + agreement * 0.5, same)
                    |> Array.sortByDescending (fun (_, score, _) -> score)
                let winner, _, supporting = scored[0]
                let prefix, core, suffix = splitPunctuation winner.Text
                let corrected =
                    if core.Length >= 3
                       && not (protectedToken.IsMatch core)
                       && not (known core)
                       && winner.Confidence < 0.9
                       && not (Char.IsUpper core[0] && index > 0) then
                        candidatesLanguages
                        |> Array.collect (fun lang -> lexicon.Suggest(lang, core, 3) |> Seq.toArray)
                        |> Array.distinct
                        |> Array.map (fun suggestion -> suggestion, Fusion.distance core suggestion)
                        |> Array.filter (fun (_, d) -> d <= 0.25)
                        |> Array.sortBy snd
                        |> Array.tryHead
                    else None
                let variants = supporting |> Array.map snd |> Array.distinct |> String.concat ","
                match corrected with
                | Some(suggestion, _) ->
                    notes[index] <- sprintf "dictionary:%s;variants:%s" language variants
                    RecognizedToken(prefix + preserveCase core suggestion + suffix, winner.Bounds, winner.Confidence, winner.Engine, winner.ModelVersion)
                | None ->
                    notes[index] <- sprintf "variants:%s" variants
                    winner)
            |> Seq.toArray
        result, (notes |> Seq.map (fun kv -> kv.Key, kv.Value) |> Map.ofSeq)
