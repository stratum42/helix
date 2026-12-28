namespace Helix.Processing

open System
open System.Security.Cryptography
open System.Text.Json
open Helix
open Helix.Adapters.Contracts

module Checkpoint =
    [<CLIMutable>]
    type Envelope =
        { Version: int
          Fingerprint: string
          Pages: Page[] }

    let private options =
        JsonSerializerOptions(IncludeFields = true)

    let fingerprint (parts: byte[][]) (config: HelixConfiguration) =
        use hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
        for part in parts do
            hash.AppendData(BitConverter.GetBytes(part.LongLength))
            hash.AppendData(part)
        let endpoint (e: VisionEndpoint) =
            if Geometry.isNull e then ""
            else sprintf "%s|%s|%A" e.BaseUrl e.Model e.Image
        let settings =
            String.concat
                "\n"
                [ endpoint config.PrimaryVision
                  endpoint config.SecondaryVision
                  string config.RasterizationDpi
                  string config.MaxPagePixels
                  string config.ProgrammaticOcrEnabled
                  string config.TesseractEnabled
                  (if isNull config.TessDataPath then "" else config.TessDataPath)
                  (if isNull config.TesseractLanguage then "" else config.TesseractLanguage)
                  (if config.TesseractEnabled then Helix.Adapters.Ocr.TessDataCatalog.LanguageString config else "")
                  string config.InterpretFigures
                  string config.ContainsHandwriting
                  string config.ContainsSpecializedNotation
                  string config.DetectHandwriting
                  string (int config.ImageProfile)
                  String.concat "," config.Languages
                  String.concat "," config.AdditionalVocabulary
                  string config.IncludeFigureImages
                  string config.SecondaryDisagreementThreshold
                  string config.MinimumNativeTextLength
                  (if isNull config.CustomSystemPrompt then "" else config.CustomSystemPrompt)
                  (sprintf "%A" config.InkColors)
                  (sprintf "%A" config.Limits)
                  (if Geometry.isNull config.Embeddings then ""
                   else
                       sprintf "%s|%s|%d|%d|%s"
                           config.Embeddings.BaseUrl
                           config.Embeddings.Model
                           config.Embeddings.Dimensions
                           config.Embeddings.MaxContextTokens
                           (if isNull config.Embeddings.TokenizerPath then "" else config.Embeddings.TokenizerPath))
                  (string config.GenerateLexemes)
                  (string config.GenerateTrigrams) ]
        hash.AppendData(Text.Encoding.UTF8.GetBytes settings)
        Convert.ToHexString(hash.GetHashAndReset())

    type Store(fingerprint: string, initial: Page[]) =
        let gate = obj ()
        let pages = Collections.Generic.SortedDictionary<int, Page>()
        do for page in initial do pages[page.Number] <- page

        member _.TryGet(number: int) =
            lock gate (fun () ->
                match pages.TryGetValue number with
                | true, page -> ValueSome page
                | _ -> ValueNone)

        member _.Save(page: Page) = lock gate (fun () -> pages[page.Number] <- page)

        member _.Serialize() : byte[] =
            lock gate (fun () ->
                if pages.Count = 0 then [||]
                else
                    JsonSerializer.SerializeToUtf8Bytes(
                        { Version = 2; Fingerprint = fingerprint; Pages = pages.Values |> Seq.toArray },
                        options))

    let serializeFromStore (records: Helix.Adapters.Storage.RecordStore) (fingerprint: string) : System.Threading.Tasks.Task<byte[]> =
        task {
            let pages = ResizeArray<Page>()
            let! stored = records.ReadAllAsync("page/", Helix.Adapters.Storage.StoreJson.Default.Page, System.Threading.CancellationToken.None)
            for page in stored do
                let! complete =
                    records.ContainsAsync(
                        Helix.Adapters.Storage.StoreKeys.Stage(page.Number, "complete"),
                        System.Threading.CancellationToken.None)
                if complete then pages.Add page
            if pages.Count = 0 then return [||]
            else
                return
                    JsonSerializer.SerializeToUtf8Bytes(
                        { Version = 2; Fingerprint = fingerprint; Pages = pages.ToArray() },
                        options)
        }

    let restore (data: byte[]) (expected: string) (validPages: Set<int>) : Page[] =
        if isNull data || data.Length = 0 then [||]
        else
            try
                let envelope = JsonSerializer.Deserialize<Envelope>(ReadOnlySpan<byte>(data), options)
                if Geometry.isNull envelope || envelope.Version <> 2 then
                    raise (HelixException(HelixErrorKind.InvalidConfiguration, "Checkpoint format is not supported."))
                if envelope.Fingerprint <> expected then
                    raise (HelixException(HelixErrorKind.InvalidConfiguration, "Checkpoint does not match the document or configuration."))
                if isNull envelope.Pages then
                    raise (HelixException(HelixErrorKind.InvalidConfiguration, "Checkpoint contains no page collection."))
                let seen = Collections.Generic.HashSet<int>()
                for page in envelope.Pages do
                    if Geometry.isNull page || isNull page.Blocks || not (validPages.Contains page.Number) || not (seen.Add page.Number) then
                        raise (HelixException(HelixErrorKind.InvalidConfiguration, "Checkpoint contains invalid pages."))
                envelope.Pages
            with
            | :? JsonException as ex ->
                raise (HelixException(HelixErrorKind.InvalidConfiguration, "Checkpoint is not valid JSON.", ex))
            | :? NotSupportedException as ex ->
                raise (HelixException(HelixErrorKind.InvalidConfiguration, "Checkpoint cannot be deserialized.", ex))
