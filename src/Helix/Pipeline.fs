namespace Helix

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Helix.Adapters
open Helix.Adapters.Extract
open Helix.Adapters.Imaging
open Helix.Adapters.Ocr
open Helix.Adapters.Security
open Helix.Adapters.Vision

module Pipeline =

    let private fail kind message checkpoint =
        { Document = Unchecked.defaultof<HelixDocument>
          Error = { Kind = kind; Message = message; Checkpoint = checkpoint } }

    let private ok document =
        { Document = document; Error = Unchecked.defaultof<HelixError> }

    let private mapFailure (ex: exn) checkpoint =
        match ex with
        | :? AdapterException as adapter ->
            let kind =
                match adapter.Kind with
                | AdapterFailureKind.ZipBomb -> HelixErrorKind.ZipBombRejection
                | AdapterFailureKind.ContentDisarm -> HelixErrorKind.ContentDisarmRejection
                | AdapterFailureKind.UnsupportedFormat -> HelixErrorKind.UnsupportedFormat
                | AdapterFailureKind.VisionEndpoint -> HelixErrorKind.VisionEndpointFailure
                | _ -> HelixErrorKind.InternalFailure
            fail kind adapter.Message checkpoint
        | :? OperationCanceledException ->
            fail HelixErrorKind.InternalFailure "The extraction was canceled." checkpoint
        | _ ->
            fail HelixErrorKind.InternalFailure ex.Message checkpoint

    let private limitsOf (config: HelixConfiguration) =
        let limits = if obj.ReferenceEquals(config.Limits, null) then ZipBombLimits.Default else config.Limits
        LimitSettings(
            MaxCompressedBytes = limits.MaxCompressedBytes,
            MaxUncompressedBytes = limits.MaxUncompressedBytes,
            MaxExpansionRatio = limits.MaxExpansionRatio,
            MaxNestingDepth = limits.MaxNestingDepth,
            MaxEntryCount = limits.MaxEntryCount)

    let private endpointSettings (endpoint: VisionEndpoint) =
        let image = if obj.ReferenceEquals(endpoint.Image, null) then VisionImageSettings.Default else endpoint.Image
        VisionEndpointSettings(
            BaseUrl = endpoint.BaseUrl,
            ApiKey = endpoint.ApiKey,
            Model = endpoint.Model,
            MaxWidth = (if image.MaxWidth.HasValue then Nullable image.MaxWidth.Value else Nullable()),
            MaxHeight = (if image.MaxHeight.HasValue then Nullable image.MaxHeight.Value else Nullable()),
            MaxPixels = (if image.MaxPixels.HasValue then Nullable image.MaxPixels.Value else Nullable()),
            MaxEncodedBytes = (if image.MaxEncodedBytes.HasValue then Nullable image.MaxEncodedBytes.Value else Nullable()),
            Format = image.Format,
            Quality = image.Quality,
            QualityFloor = image.QualityFloor,
            LongEdge = (if image.LongEdge.HasValue then Nullable image.LongEdge.Value else Nullable()),
            Timeout = (if endpoint.Timeout = TimeSpan.Zero then TimeSpan.FromSeconds 60.0 else endpoint.Timeout),
            RetryLimit = endpoint.RetryLimit)

    let private hasEndpoint (endpoint: VisionEndpoint) =
        not (obj.ReferenceEquals(endpoint, null)) && not (String.IsNullOrWhiteSpace endpoint.BaseUrl) && not (String.IsNullOrWhiteSpace endpoint.Model)

    let private hashOf (bytes: byte[]) =
        Convert.ToHexString(SHA256.HashData bytes)

    let private readAll (stream: Stream) (config: HelixConfiguration) =
        LimitInspector.ReadBounded(stream, limitsOf config)

    let private needsVision (config: HelixConfiguration) (page: RawPage) =
        page.NeedsRecognition || config.ContainsHandwriting || config.ContainsSpecializedNotation || (config.InterpretFigures && page.Blocks |> Seq.exists (fun b -> b.Kind = "figure"))

    let private ocrTokens (config: HelixConfiguration) (image: RasterImage) =
        if not config.ProgrammaticOcrEnabled then []
        else
            let paddle = PaddleOcrEngine.Recognize image |> Seq.toList
            if config.TesseractEnabled then
                let tess = TesseractOcrEngine.Recognize(image, config.TessDataPath, config.TesseractLanguage) |> Seq.toList
                paddle @ tess
            else paddle

    let private callVision (endpoint: VisionEndpoint) (image: RasterImage) (prompt: string) figure ct =
        task {
            let prepared = Preprocessor.PrepareForVision(image, endpointSettings endpoint)
            return! VisionClient.TranscribeAsync(endpointSettings endpoint, prepared, prompt, figure, ct)
        }

    let private interpretFigures (config: HelixConfiguration) (image: RasterImage) (blocks: Block list) ct =
        task {
            if not config.InterpretFigures || not (hasEndpoint config.PrimaryVision) then
                return blocks
            else
                let mutable updated = blocks
                for i in 0 .. blocks.Length - 1 do
                    let block = updated[i]
                    if block.Kind = "figure" && String.IsNullOrWhiteSpace block.Interpretation then
                        let! vision = callVision config.PrimaryVision image config.CustomSystemPrompt true ct
                        let interpretation = if String.IsNullOrWhiteSpace vision.Interpretation then vision.Blocks |> Seq.tryHead |> Option.map (fun b -> b.Text) |> Option.defaultValue "" else vision.Interpretation
                        updated <- updated |> List.mapi (fun j b -> if j = i then { b with Interpretation = interpretation } else b)
                return updated
        }

    let private processRecognizedPage config (page: RawPage) (image: RasterImage) ct =
        task {
            let prepared = Preprocessor.PrepareForOcr image
            let steps = prepared.Preprocessing |> Seq.toList
            let tokens = ocrTokens config prepared
            if needsVision config page && not (hasEndpoint config.PrimaryVision) then
                raise (AdapterException(AdapterFailureKind.VisionEndpoint, "A primary vision endpoint is required for pages that need vision processing."))

            let! primary =
                task {
                    if needsVision config page then
                        let! result = callVision config.PrimaryVision prepared config.CustomSystemPrompt false ct
                        return Some result
                    else return None
                }

            let ocrConfidence =
                if tokens.IsEmpty then 0.0 else tokens |> List.averageBy (fun t -> t.Confidence)

            let disagree =
                match primary with
                | Some v -> ocrConfidence < 0.75 || v.Blocks |> Seq.exists (fun b -> b.Confidence < 0.6)
                | None -> false

            let! secondary =
                task {
                    if disagree && hasEndpoint config.SecondaryVision then
                        try
                            let! result = callVision config.SecondaryVision prepared config.CustomSystemPrompt false ct
                            return Some result
                        with _ ->
                            return None
                    else return None
                }

            let fused = Fusion.fusePage config page tokens primary secondary steps
            let orderedRaw =
                fused
                |> List.map (fun b ->
                    RawBlock(Kind = b.Kind, Text = b.Text, Bounds = Box(X = b.Bounds.X, Y = b.Bounds.Y, Width = b.Bounds.Width, Height = b.Bounds.Height), Confidence = b.Confidence, Source = "fused"))
            let order = ReadingOrder.order page.Width orderedRaw
            let reordered =
                order
                |> List.mapi (fun i raw ->
                    let matchBlock = fused |> List.find (fun b -> b.Text = raw.Text && abs (b.Bounds.Y - raw.Bounds.Y) < 0.01)
                    { matchBlock with ReadingOrder = i + 1 })
            let! withFigures = interpretFigures config prepared reordered ct
            return
                { Number = page.Number
                  Width = page.Width
                  Height = page.Height
                  Blocks = withFigures |> List.toArray }
        }

    let private nativePage (config: HelixConfiguration) (page: RawPage) =
        let ordered = ReadingOrder.order page.Width (page.Blocks |> Seq.toList)
        let blocks =
            ordered
            |> List.mapi (fun i raw ->
                let single = RawPage(Number = page.Number, Width = page.Width, Height = page.Height, NeedsRecognition = page.NeedsRecognition, TextLayerReliable = page.TextLayerReliable, Blocks = System.Collections.Generic.List<RawBlock>([ raw ]))
                let fused = Fusion.fusePage config single [] None None []
                let block = fused |> List.head
                { block with ReadingOrder = i + 1 })
        { Number = page.Number; Width = page.Width; Height = page.Height; Blocks = blocks |> List.toArray }

    let private checkpointBytes (hash: string) (pages: Page list) =
        let payload = {| Hash = hash; Pages = pages |}
        JsonSerializer.SerializeToUtf8Bytes payload

    let private tryResume (checkpoint: byte[]) (hash: string) =
        if isNull checkpoint || checkpoint.Length = 0 then []
        else
            try
                use doc = JsonDocument.Parse checkpoint
                let root = doc.RootElement
                let stored = root.GetProperty("Hash").GetString()
                if stored <> hash then []
                else
                    JsonSerializer.Deserialize<Page[]>(root.GetProperty("Pages").GetRawText()) |> Array.toList
            with _ -> []

    let limitsFor (config: HelixConfiguration) = limitsOf config

    let failure (ex: exn) = mapFailure ex null

    let extractBytes (bytes: byte[]) (supplied: PageImage[]) (config: HelixConfiguration) (checkpoint: byte[]) (ct: CancellationToken) =
        task {
            let mutable completed: Page list = []
            let hash = hashOf bytes
            try
                let config = if obj.ReferenceEquals(config, null) then HelixConfiguration.Default else config
                let resumed = tryResume checkpoint hash
                completed <- resumed
                let doneNumbers = resumed |> List.map (fun p -> p.Number) |> Set.ofList

                let format, raw =
                    if not (isNull supplied) && supplied.Length > 0 && (isNull bytes || bytes.Length = 0) then
                        let pages =
                            supplied
                            |> Array.mapi (fun i img ->
                                RawPage(Number = (if img.PageNumber > 0 then img.PageNumber else i + 1), Width = 0.0, Height = 0.0, NeedsRecognition = true, TextLayerReliable = false))
                            |> Array.toList
                        "images", RawDocument(Format = "images", Pages = ResizeArray pages)
                    else
                        let inspected = SecurityGate.InspectAndSanitize(bytes, limitsOf config)
                        let fmt = inspected.Format
                        let sanitized = inspected.Bytes
                        let extracted = if fmt = "docx" then WordExtractor.Extract sanitized else PdfExtractor.Extract sanitized
                        fmt, extracted

                let parallelism = max 1 config.MaxDegreeOfParallelism
                use gate = new SemaphoreSlim(parallelism)
                let pages = raw.Pages |> Seq.toList
                let results = Array.zeroCreate pages.Length

                let work =
                    pages
                    |> List.mapi (fun index page ->
                        task {
                            do! gate.WaitAsync ct
                            try
                                if doneNumbers.Contains page.Number then
                                    results[index] <- resumed |> List.find (fun p -> p.Number = page.Number)
                                elif page.NeedsRecognition || config.ContainsHandwriting || config.ContainsSpecializedNotation then
                                    let image =
                                        if not (isNull supplied) && supplied.Length > 0 then
                                            let matchImage = supplied |> Array.tryFind (fun s -> s.PageNumber = page.Number || (s.PageNumber = 0 && page.Number = index + 1))
                                            match matchImage with
                                            | Some img -> ImageCodec.Decode(img.Bytes, page.Number)
                                            | None when format = "pdf" -> PdfRasterizer.RenderPage(bytes, page.Number, config.RasterizationDpi, config.MaxPagePixels)
                                            | None -> raise (AdapterException(AdapterFailureKind.UnsupportedFormat, "A page image was required but not supplied."))
                                        elif format = "pdf" then
                                            let sanitized = SecurityGate.InspectAndSanitize(bytes, limitsOf config).Bytes
                                            PdfRasterizer.RenderPage(sanitized, page.Number, config.RasterizationDpi, config.MaxPagePixels)
                                        else
                                            raise (AdapterException(AdapterFailureKind.UnsupportedFormat, "Recognition requires a PDF or page images."))
                                    let pageWithSize =
                                        if page.Width <= 0.0 then RawPage(Number = page.Number, Width = float image.Width, Height = float image.Height, NeedsRecognition = true, TextLayerReliable = false, Blocks = page.Blocks)
                                        else page
                                    let! processed = processRecognizedPage config pageWithSize image ct
                                    results[index] <- processed
                                else
                                    results[index] <- nativePage config page
                            finally
                                gate.Release() |> ignore
                        })

                let! _ = Task.WhenAll(work |> List.toArray)
                completed <- results |> Array.toList
                return ok { Format = format; Pages = results }
            with ex ->
                let checkpointOut = if completed.IsEmpty then null else checkpointBytes hash completed
                return mapFailure ex checkpointOut
        }
