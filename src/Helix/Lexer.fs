namespace Helix.Processing

open System
open Helix
open Helix.Adapters.Language

/// Multilingual lexer for the 24 official EU languages plus English.
module Lexer =
    let private emptyLanguages : string[] = [||]

    let private languagesOf (config: HelixConfiguration) =
        if Geometry.isNull config || isNull config.Languages then emptyLanguages
        else config.Languages

    let private languageOf (site: StructuralUnits.TextSite) (config: HelixConfiguration) (lexicon: ILexicon) (words: string[]) =
        let configured = languagesOf config
        if not (String.IsNullOrWhiteSpace site.Language) then site.Language
        elif configured.Length = 1 then configured[0]
        elif isNull (box lexicon) || words.Length = 0 then ""
        else lexicon.DetectLanguage words

    let private normalize (surface: string) =
        (Unicode.nfc surface).ToLowerInvariant()

    let private contains (lexicon: ILexicon) (language: string) (word: string) =
        not (isNull (box lexicon))
        && not (String.IsNullOrWhiteSpace language)
        && not (String.IsNullOrWhiteSpace word)
        && lexicon.Contains(language, word)

    /// Unique concatenation of dictionary words, or None when the split is missing or ambiguous.
    let private compoundParts (lexicon: ILexicon) (language: string) (normalized: string) : string[] option =
        if not (TextScan.SupportsCompounding language) then None
        elif normalized.Length < 6 || normalized.Length > 48 then None
        else
            let n = normalized.Length
            let ways = Array.zeroCreate<int> (n + 1)
            let prev = Array.create (n + 1) -1
            let partAt = Array.create (n + 1) ""
            ways[0] <- 1
            for i in 0 .. n - 1 do
                if ways[i] > 0 then
                    for j in i + 3 .. n do
                        if not (i = 0 && j = n) then
                            let part = normalized.Substring(i, j - i)
                            if contains lexicon language part then
                                if ways[j] = 0 && ways[i] = 1 then
                                    prev[j] <- i
                                    partAt[j] <- part
                                ways[j] <- min 2 (ways[j] + ways[i])
            if ways[n] <> 1 || prev[n] < 0 then None
            else
                let parts = ResizeArray<string>()
                let mutable cursor = n
                let mutable ok = true
                while ok && cursor > 0 do
                    let start = prev[cursor]
                    if start < 0 || String.IsNullOrEmpty partAt[cursor] then ok <- false
                    else
                        parts.Add partAt[cursor]
                        cursor <- start
                if not ok || parts.Count < 2 then None
                else
                    parts.Reverse()
                    Some(parts.ToArray())

    let private lexSite (lexicon: ILexicon) (config: HelixConfiguration) (site: StructuralUnits.TextSite) (output: ResizeArray<Lexeme>) =
        let prepared = Unicode.nfc site.Text
        if prepared.Length > 0 then
            let tokens = TextScan.Tokenize prepared
            let surfaces =
                tokens
                |> Array.choose (fun token ->
                    if token.Kind = ScanKind.Word then Some(prepared.Substring(token.Start, token.Length))
                    else None)
            let language = languageOf site config lexicon surfaces
            for token in tokens do
                let surface = prepared.Substring(token.Start, token.Length)
                let normalized = normalize surface
                let parts =
                    if token.Kind = ScanKind.Word then compoundParts lexicon language normalized
                    else None
                let inDictionary =
                    match parts with
                    | Some _ -> true
                    | None -> token.Kind = ScanKind.Word && contains lexicon language normalized
                output.Add
                    { ElementId = site.ElementId
                      PageNumber = site.PageNumber
                      ReadingOrder = site.ReadingOrder
                      Kind = LanguagePrimitives.EnumOfValue(int token.Kind)
                      Surface = surface
                      Normalized = normalized
                      Language = language
                      Start = token.Start
                      Length = token.Length
                      InDictionary = inDictionary
                      Components = match parts with Some values -> values | None -> [||] }

    /// Lexes every structural text on the page. Invalid UTF-16 is replaced before scanning.
    let analyze (lexicon: ILexicon) (config: HelixConfiguration) (page: Page) : Lexeme[] =
        if Geometry.isNull page then [||]
        else
            let output = ResizeArray<Lexeme>()
            let cfg = if Geometry.isNull config then HelixConfiguration.Default else config
            for site in StructuralUnits.sites page do
                lexSite lexicon cfg site output
            output.ToArray()
