namespace Helix.Processing

open System
open System.Collections.Generic
open System.Collections.Immutable
open System.Threading
open System.Threading.Tasks
open Helix
open Helix.Adapters.Contracts
open Helix.Adapters.Imaging
open Helix.Adapters.Language
open Helix.Adapters.Ocr
open Helix.Adapters.Inference
open Helix.Adapters.Runtime
open Helix.Adapters.Storage
open Helix.Adapters.Vision

module Pipeline =

    type private Services(config: HelixConfiguration, inference: InferenceRuntime, store: RecordStore, cancellationToken: CancellationToken) =
        let ocr = lazy (OcrEngineFactory.Create config)
        let lexicon = lazy (LexiconFactory.Create config)
        let session = lazy (inference.CreateSession(config, store, cancellationToken))
        let embeddings =
            lazy
                (if Geometry.isNull config.Embeddings
                    || String.IsNullOrWhiteSpace config.Embeddings.BaseUrl
                    || String.IsNullOrWhiteSpace config.Embeddings.Model then None
                 else Some(session.Value.CreateEmbeddingClient()))
        let primary =
            lazy
                (if Geometry.isNull config.PrimaryVision then
                     raise (HelixException(HelixErrorKind.VisionEndpointFailure, "A primary vision endpoint is required for pages that need vision processing."))
                 else session.Value.CreateVisionClient(config.PrimaryVision, "primary", config.CustomSystemPrompt))
        let secondary =
            lazy
                (if Geometry.isNull config.SecondaryVision then None
                 else Some(session.Value.CreateVisionClient(config.SecondaryVision, "secondary", config.CustomSystemPrompt)))

        member _.Ocr = ocr.Value
        member _.Lexicon = lexicon.Value
        member _.Primary = primary.Value
        member _.Secondary = secondary.Value
        member _.Embeddings = embeddings.Value
        member _.Session = session.Value
        member _.CallbackFailures =
            if session.IsValueCreated then session.Value.CallbackFailures else 0

        interface IDisposable with
            member _.Dispose() =
                if ocr.IsValueCreated then
                    for engine in ocr.Value do engine.Dispose()
                if primary.IsValueCreated then primary.Value.Dispose()
                if secondary.IsValueCreated then
                    secondary.Value |> Option.iter (fun client -> client.Dispose())
                if session.IsValueCreated then session.Value.Dispose()

    type private Recognized =
        { Native: Block[]
          Ocr: Block[]
          Primary: Block[]
          Visual: Block[]
          HighContrast: bool }

    let private array (values: ImmutableArray<'T>) =
        if values.IsDefault then [||] else System.Linq.Enumerable.ToArray(values)

    let private immutable (values: 'T[]) = ImmutableArray.Create<'T>(values)

    type private KindPolicy =
        { KeepSourceOrder: bool
          SegmentConversation: bool
          IncludeImagesByDefault: bool
          Scale: HelixConfiguration -> float }

    let private unitScale (_: HelixConfiguration) = 1.0

    let private kindPolicies =
        [| { KeepSourceOrder = true; SegmentConversation = false; IncludeImagesByDefault = false; Scale = unitScale }
           { KeepSourceOrder = false; SegmentConversation = false; IncludeImagesByDefault = false; Scale = fun config -> float config.RasterizationDpi / 72.0 }
           { KeepSourceOrder = false; SegmentConversation = true; IncludeImagesByDefault = true; Scale = unitScale }
           { KeepSourceOrder = false; SegmentConversation = true; IncludeImagesByDefault = true; Scale = unitScale }
           { KeepSourceOrder = false; SegmentConversation = true; IncludeImagesByDefault = true; Scale = unitScale }
           { KeepSourceOrder = false; SegmentConversation = false; IncludeImagesByDefault = true; Scale = fun config -> float config.RasterizationDpi / 96.0 }
           { KeepSourceOrder = false; SegmentConversation = true; IncludeImagesByDefault = true; Scale = unitScale }
           { KeepSourceOrder = true; SegmentConversation = false; IncludeImagesByDefault = false; Scale = unitScale } |]

    let private policy (kind: DocumentKind) =
        let index = int kind
        if index >= 0 && index < kindPolicies.Length then kindPolicies[index]
        else kindPolicies[int DocumentKind.Jpeg]

    let private includeImages (config: HelixConfiguration) (kind: DocumentKind) =
        if config.IncludeFigureImages.HasValue then config.IncludeFigureImages.Value
        else (policy kind).IncludeImagesByDefault

    let private moveToken (t: Transform) (token: RecognizedToken) =
        RecognizedToken(token.Text, t.Map token.Bounds, token.Confidence, token.Engine, token.ModelVersion)

    let private callVision
        (runtime: ExecutionRuntime)
        (client: IVisionClient)
        (settings: VisionEndpoint)
        (page: int)
        (image: Raster)
        (kind: VisionRequestKind)
        (languages: string[])
        : Task<VisionResponse> =
        task {
            let! encoded =
                runtime.CpuAsync(
                    "vision-encode",
                    page,
                    fun _ -> RasterCodec.EncodeForVision(image, settings.Image, runtime))
            let! response =
                runtime.VisionAsync(
                    "vision",
                    page,
                    fun ct -> client.SendAsync(VisionRequest(kind, encoded, immutable languages, page), ct))
            let scale = Transform.Scale(float image.Width / float encoded.Width, float image.Height / float encoded.Height)
            return VisionResponse(
                array response.Blocks |> Array.map (Geometry.transform scale) |> immutable,
                response.Interpretation,
                response.ModelVersion)
        }

    let private runOcr
        (runtime: ExecutionRuntime)
        (services: Services)
        (config: HelixConfiguration)
        (page: int)
        (image: Raster)
        (variant: string)
        (steps: string[])
        (profile: ImageProfile)
        : Task<OcrHypothesis[]> =
        task {
            let scripts = Recognition.scripts config services.Lexicon
            let tesseractJobs (engine: IOcrEngine) (scripts: OcrScript[]) =
                [| engine, (if scripts.Length = 0 then OcrScript.Latin else scripts[0]) |]
            let scriptJobs (engine: IOcrEngine) (scripts: OcrScript[]) =
                [| for script in scripts -> engine, script |]
            let engineJobs =
                dict [ "tesseract", tesseractJobs ]
            let jobsFor (engine: IOcrEngine) =
                match engineJobs.TryGetValue engine.Name with
                | true, build -> build engine scripts
                | _ -> scriptJobs engine scripts
            let jobs = services.Ocr |> Seq.collect jobsFor |> Seq.toArray
            return!
                ExecutionRuntime.MapAsync(
                    jobs,
                    max 1 (min jobs.Length runtime.Parallelism),
                    fun (engine, script) _ ->
                        runtime.CpuTaskAsync(
                            "ocr",
                            page,
                            fun ct ->
                                task {
                                    let! result = engine.Recognize(image, script, profile, ct)
                                    return
                                        OcrHypothesis(
                                            result.Engine,
                                            variant,
                                            result.Tokens,
                                            immutable (Array.append steps (array result.Preprocessing) |> Array.distinct))
                                }))
        }

    let private setHandwriting (config: HelixConfiguration) (block: Block) =
        let note = if config.ContainsHandwriting then "handwriting:configured" else "handwriting:detected"
        let content =
            if Geometry.isNull block.TextContent then
                { Level = 0; IndentLevel = 0; Language = block.Provenance.Language; IsHandwritten = true; Lines = [||] }
            else { block.TextContent with IsHandwritten = true }
        { block with
            TextContent = content
            Provenance = { block.Provenance with Notes = Array.append block.Provenance.Notes [| note |] |> Array.distinct } }

    let private detectHandwriting
        (runtime: ExecutionRuntime)
        (services: Services)
        (config: HelixConfiguration)
        (page: int)
        (image: Raster)
        (blocks: Block[])
        : Task<BoundingBox[]> =
        runtime.CpuAsync(
            "handwriting-detection",
            page,
            fun ct ->
                if config.ContainsHandwriting then [| { X = 0.0; Y = 0.0; Width = float image.Width; Height = float image.Height } |]
                elif not config.DetectHandwriting then [||]
                else
                    let lexicon = services.Lexicon
                    blocks
                    |> Array.collect (fun block ->
                        if Geometry.isNull block.TextContent then [||] else block.TextContent.Lines)
                    |> Array.choose (fun line ->
                        ct.ThrowIfCancellationRequested()
                        let visual = VisualAnalysis.HandwritingScore(image, line.Bounds, runtime.Kernels)
                        let words =
                            line.Text.Split([| ' ' |], StringSplitOptions.RemoveEmptyEntries)
                            |> Array.map (fun w -> w.Trim([| '.'; ','; ';'; ':'; '!'; '?'; '"'; '\'' |]))
                            |> Array.filter (fun w -> w.Length > 1)
                        let language = if words.Length = 0 then "" else lexicon.DetectLanguage words
                        let known =
                            if String.IsNullOrEmpty language || words.Length = 0 then 1.0
                            else float (words |> Array.filter (fun w -> lexicon.Contains(language, w)) |> Array.length) / float words.Length
                        let score =
                            visual * 0.65
                            + (1.0 - Math.Clamp(line.Confidence, 0.0, 1.0)) * 0.20
                            + (1.0 - known) * 0.15
                        if score >= 0.52 then Some line.Bounds else None))

    let private mergeRegions (regions: BoundingBox[]) =
        let result = ResizeArray<BoundingBox>()
        for region in regions |> Array.sortBy (fun b -> b.Y, b.X) do
            let mutable merged = false
            for i in 0 .. result.Count - 1 do
                if not merged then
                    let current = result[i]
                    let expanded =
                        BoundingBox.FromEdges(
                            current.X - 4.0,
                            current.Y - 4.0,
                            current.Right + 4.0,
                            current.Bottom + max 4.0 (current.Height * 0.6))
                    if (expanded.Intersection region).Area > 0.0 then
                        result[i] <- current.Union region
                        merged <- true
            if not merged then result.Add region
        result.ToArray()

    let private handwritingBlocks
        (runtime: ExecutionRuntime)
        (services: Services)
        (config: HelixConfiguration)
        (page: int)
        (prepared: PreparedPage)
        (region: BoundingBox)
        : Task<Block[]> =
        task {
            let bounds = Geometry.clamp (float prepared.Color.Width) (float prepared.Color.Height) region
            use crop = prepared.Color.Crop bounds
            let offset = Transform.Translation(Math.Floor bounds.X, Math.Floor bounds.Y)
            let! masks =
                runtime.CpuAsync(
                    "handwriting-masks",
                    page,
                    fun ct -> ColorMasks.Create(crop, config.InkColors, runtime, ct))
            try
                let steps = array prepared.Steps
                let variants =
                    Array.append
                        [| "baseline", crop |]
                        (masks |> Seq.map (fun m -> m.Name, m.Image) |> Seq.toArray)
                let! hypotheses =
                    ExecutionRuntime.MapAsync(
                        variants,
                        variants.Length,
                        fun (name, image) _ ->
                            let variantSteps =
                                if name = "baseline" then steps
                                else Array.append steps [| "color-mask:" + name |]
                            runOcr runtime services config page image name variantSteps ImageProfile.Screenshot)
                let all = Array.concat hypotheses
                let! tokens, notes =
                    runtime.CpuAsync(
                        "dictionary-disambiguation",
                        page,
                        fun _ -> Recognition.disambiguate services.Lexicon config all)
                let mapped = tokens |> Array.map (moveToken offset)
                let blocks = Layout.fromTokens mapped [||] [||] (Array.append steps [| "handwriting" |])
                return
                    blocks
                    |> Array.map (fun block ->
                        let block = Recognition.annotate services.Lexicon config block
                        let related =
                            mapped
                            |> Array.indexed
                            |> Array.choose (fun (i, t) ->
                                if Geometry.containsCenter block.Bounds t.Bounds then Map.tryFind i notes else None)
                            |> Array.distinct
                        let marked = setHandwriting config block
                        { marked with
                            Provenance =
                                { marked.Provenance with
                                    Notes = Array.append marked.Provenance.Notes (related |> Array.truncate 8) } })
            finally
                for mask in masks do mask.Dispose()
        }

    let private contrastIsHigh (runtime: ExecutionRuntime) (image: Raster) (page: int) =
        runtime.CpuAsync(
            "contrast-analysis",
            page,
            fun ct ->
                let mutable extreme = 0
                let mutable count = 0
                let pixels = image.Pixels
                let mutable i = 0
                let step = max 4 ((pixels.Length / 20000 / 4) * 4)
                while i + 3 < pixels.Length do
                    let value = (int pixels[i] + int pixels[i + 1] + int pixels[i + 2]) / 3
                    if value < 80 || value > 180 then extreme <- extreme + 1
                    count <- count + 1
                    i <- i + step
                ct.ThrowIfCancellationRequested()
                count = 0 || float extreme / float count >= 0.65)

    let private candidate origin block : Fusion.Candidate = { Block = block; Origin = origin }

    let private tesseractBlock (block: Block) =
        not (Geometry.isNull block.Provenance)
        && not (isNull block.Provenance.Sources)
        && block.Provenance.Sources |> Array.exists (fun source -> source = "tesseract")

    let private mergeOcr (current: Block[]) (other: Block[]) =
        let retained = ResizeArray<Block>(current)
        for block in other do
            let mutable matched = -1
            let mutable best = 0.0
            for i in 0 .. retained.Count - 1 do
                let score = Geometry.iou retained[i].Bounds block.Bounds
                if score > best then
                    best <- score
                    matched <- i
            if matched >= 0 && best >= 0.45 then
                let existing = retained[matched]
                let close = abs (existing.Confidence - block.Confidence) <= 0.05
                let preferNew =
                    block.Confidence > existing.Confidence + 0.05
                    || (close && tesseractBlock block && not (tesseractBlock existing))
                if preferNew then retained[matched] <- block
            else
                retained.Add block
        retained.ToArray()

    let private combineEngines (groups: Block[][]) =
        if groups.Length = 0 then [||]
        else groups |> Array.reduce mergeOcr

    let private recognize
        (runtime: ExecutionRuntime)
        (services: Services)
        (config: HelixConfiguration)
        (work: PageWork)
        : Task<Recognized> =
        task {
            let source = work.Source
            let page = source.Descriptor.Number
            let prepared = work.Prepared
            if Geometry.isNull prepared then
                return
                    { Native = array source.Native
                      Ocr = [||]
                      Primary = [||]
                      Visual = [||]
                      HighContrast = true }
            else
                let steps = array prepared.Steps
                let ocrTask =
                    if config.ProgrammaticOcrEnabled || config.TesseractEnabled then
                        runOcr runtime services config page prepared.Ocr "standard" steps prepared.Profile
                    else Task.FromResult([||])
                let visionTask =
                    callVision runtime services.Primary config.PrimaryVision page prepared.Color
                        (if config.ContainsHandwriting then VisionRequestKind.Handwriting else VisionRequestKind.Transcription)
                        config.Languages

                // Analyze handwriting as soon as OCR completes, concurrently with the vision request.
                let localHandwriting =
                    task {
                        let! hypotheses = ocrTask
                        let tokens = hypotheses |> Array.collect (fun hypothesis -> array hypothesis.Tokens)
                        let primaryOcr =
                            if tokens.Length = 0 then [||]
                            else Layout.fromTokens tokens [||] [||] (if hypotheses.Length = 0 then [||] else array hypotheses[0].Preprocessing)
                        let! regions = detectHandwriting runtime services config page prepared.Color primaryOcr
                        let merged = mergeRegions regions
                        let! blocks =
                            ExecutionRuntime.MapAsync(
                                merged,
                                runtime.Parallelism,
                                fun region _ -> handwritingBlocks runtime services config page prepared region)
                        return merged, Array.concat blocks
                    }

                do! ExecutionRuntime.Join(ocrTask, visionTask, localHandwriting)
                let! hypotheses = ocrTask
                let! primaryResponse = visionTask
                let! initialRegions, initialHandwriting = localHandwriting
                let primary = array primaryResponse.Blocks

                let visionRegions =
                    primary
                    |> Array.collect (fun b -> Geometry.descendants b |> Seq.toArray)
                    |> Array.choose (fun b ->
                        if not (Geometry.isNull b.TextContent) && b.TextContent.IsHandwritten then Some b.Bounds
                        else None)
                    |> Array.filter (fun region ->
                        initialRegions |> Array.forall (fun existing -> Geometry.overlap existing region < 0.5))
                    |> mergeRegions

                let! additional =
                    if config.DetectHandwriting || config.ContainsHandwriting then
                        ExecutionRuntime.MapAsync(
                            visionRegions,
                            runtime.Parallelism,
                            fun region _ -> handwritingBlocks runtime services config page prepared region)
                    else Task.FromResult([||])

                let handwrittenRegions = Array.append initialRegions visionRegions
                let handwritten = Array.append initialHandwriting (Array.concat additional)
                let inHandwriting (b: BoundingBox) =
                    handwrittenRegions |> Array.exists (fun region -> Geometry.containsCenter region b)

                let! lines =
                    runtime.CpuAsync(
                        "ruled-lines",
                        page,
                        fun ct -> VisualAnalysis.DetectLines(prepared.Color, runtime, ct))

                let! ocrBlocks =
                    ExecutionRuntime.MapAsync(
                        hypotheses,
                        runtime.Parallelism,
                        fun hypothesis _ ->
                            runtime.CpuAsync(
                                "layout",
                                page,
                                fun _ ->
                                    let tokens = array hypothesis.Tokens |> Array.filter (fun (t: RecognizedToken) -> not (inHandwriting t.Bounds))
                                    Layout.fromTokens tokens (array lines.Horizontal) (array lines.Vertical) (array hypothesis.Preprocessing)
                                    |> Array.map (Recognition.annotate services.Lexicon config)))

                let allTokens = hypotheses |> Array.collect (fun h -> array h.Tokens)
                let! visual =
                    runtime.CpuAsync(
                        "visual-regions",
                        page,
                        fun ct ->
                            VisualAnalysis.DetectRegions(prepared.Color, immutable allTokens, runtime, ct)
                            |> array
                            |> Array.map (fun (region: VisualRegion) ->
                                let chart =
                                    if region.Type = ElementType.Chart then
                                        VisualAnalysis.AnalyzeChart(prepared.Color, region.Bounds, immutable allTokens)
                                    else Unchecked.defaultof<ChartInfo>
                                { Elements.create region.Type "" region.Bounds region.Confidence (Elements.source "visual-layout") with
                                    Chart = chart }))

                let ocrWithHandwriting = Array.append (combineEngines ocrBlocks) handwritten
                let! secondary =
                    task {
                        if not (Geometry.isNull config.SecondaryVision) then
                            let needsReview =
                                primary.Length = 0
                                || (primary |> Array.averageBy (fun b -> b.Confidence)) < 0.65
                                || Fusion.disagreement primary ocrWithHandwriting > config.SecondaryDisagreementThreshold
                            if needsReview then
                                try
                                    let! response =
                                        callVision runtime services.Secondary.Value config.SecondaryVision page prepared.Color
                                            (if config.ContainsHandwriting then VisionRequestKind.Handwriting else VisionRequestKind.Transcription)
                                            config.Languages
                                    return array response.Blocks
                                with
                                | :? OperationCanceledException when runtime.Token.IsCancellationRequested ->
                                    return raise (OperationCanceledException(runtime.Token))
                                | :? HelixException as error when error.Kind = HelixErrorKind.VisionEndpointFailure ->
                                    return [||]
                                | :? System.Net.Http.HttpRequestException -> return [||]
                                | :? TimeoutException -> return [||]
                            else return [||]
                        else return [||]
                    }

                let reconciled =
                    Fusion.reconcile config.SecondaryDisagreementThreshold primary secondary ocrWithHandwriting

                let lexicon = services.Lexicon
                let lexicalScore language (text: string) =
                    let words = text.Split([| ' '; '\n'; '\t' |], StringSplitOptions.RemoveEmptyEntries)
                    if words.Length = 0 || String.IsNullOrEmpty language then 0.0
                    else float (words |> Array.filter (fun w -> lexicon.Contains(language, w)) |> Array.length) / float words.Length

                let adjustedPrimary =
                    reconciled
                    |> Array.map (fun block ->
                        if inHandwriting block.Bounds then
                            let matching = handwritten |> Array.filter (fun h -> Geometry.overlap h.Bounds block.Bounds >= 0.6)
                            if matching.Length = 1 then
                                let h = matching[0]
                                let language = h.Provenance.Language
                                if lexicalScore language h.Text > lexicalScore language block.Text + 0.25 && h.Confidence >= 0.75 then h
                                else setHandwriting config block
                            else setHandwriting config block
                        else block)

                let! contrast = contrastIsHigh runtime prepared.Color page
                let project (blocks: Block[]) =
                    let mapped = blocks |> Array.map (Geometry.transform prepared.ToPage)
                    if source.Recognition = RecognitionMode.Regions then
                        let regions = array source.RecognitionRegions
                        mapped
                        |> Array.filter (fun b ->
                            regions |> Array.exists (fun r -> Geometry.overlap r b.Bounds >= 0.5))
                    else mapped

                return
                    { Native = array source.Native
                      Ocr = project ocrWithHandwriting
                      Primary = project adjustedPrimary
                      Visual = project visual
                      HighContrast = contrast }
        }

    let private fusePage (config: HelixConfiguration) (source: SourcePage) (recognized: Recognized) =
        let all =
            Array.concat
                [ recognized.Native |> Array.map (candidate Fusion.Origin.Native)
                  recognized.Ocr |> Array.map (candidate Fusion.Origin.Ocr)
                  recognized.Primary |> Array.map (candidate Fusion.Origin.PrimaryVision)
                  recognized.Visual |> Array.map (candidate Fusion.Origin.Visual) ]
        Fusion.fuse
            { NativeReliable = source.Recognition <> RecognitionMode.Full
              PreferVision = config.ContainsHandwriting || config.ContainsSpecializedNotation
              HighContrast = recognized.HighContrast }
            all

    let rec private mapTree (f: Block -> Task<Block>) (block: Block) : Task<Block> =
        task {
            let! current = f block
            let! children =
                ExecutionRuntime.MapAsync(current.Children, max 1 current.Children.Length, fun child _ -> mapTree f child)
            let! cells =
                ExecutionRuntime.MapAsync(
                    current.Cells,
                    max 1 current.Cells.Length,
                    fun cell _ ->
                        task {
                            let! content =
                                ExecutionRuntime.MapAsync(cell.Content, max 1 cell.Content.Length, fun child _ -> mapTree f child)
                            return { cell with Content = content }
                        })
            return { current with Children = children; Cells = cells }
        }

    let private finishFigures
        (runtime: ExecutionRuntime)
        (services: Services)
        (config: HelixConfiguration)
        (kind: DocumentKind)
        (work: PageWork)
        : Task =
        task {
            let page = work.Source.Descriptor.Number
            let prepared = work.Prepared

            let withImage (block: Block) (action: Raster -> Task<'T>) : Task<'T option> =
                task {
                    if not (Geometry.isNull block.Image) && not (isNull block.Image.Data) && block.Image.Data.Length > 0 then
                        let! decoded =
                            runtime.CpuAsync(
                                "embedded-image-decode",
                                page,
                                fun _ ->
                                    let budget = SecurityBudget(config)
                                    RasterCodec.Decode(ReadOnlySpan<byte>(block.Image.Data), budget, runtime, 1))
                        use _ = decoded
                        let! result = action decoded
                        return Some result
                    elif not (Geometry.isNull prepared) then
                        let local = prepared.ToPage.Inverse().Map block.Bounds
                        let clipped = Geometry.clamp (float prepared.Color.Width) (float prepared.Color.Height) local
                        if clipped.Width < 1.0 || clipped.Height < 1.0 then return None
                        else
                            use crop = prepared.Color.Crop clipped
                            let! result = action crop
                            return Some result
                    else return None
                }

            let processFigure (block: Block) : Task<Block> =
                task {
                    if block.Kind <> "figure" then return block
                    else
                        let needsImage = includeImages config kind
                        let needsInterpretation =
                            config.InterpretFigures
                            && String.IsNullOrEmpty block.Interpretation
                            && (Geometry.isNull block.Chart || block.Chart.Series.Length = 0)
                        let needsEmbeddedRecognition =
                            work.Source.Recognition <> RecognitionMode.Full
                            && not (Geometry.isNull block.Image)
                            && (config.ProgrammaticOcrEnabled || config.TesseractEnabled)
                            && block.Children.Length = 0

                        if not (needsImage || needsInterpretation || needsEmbeddedRecognition) then
                            return { block with Image = Unchecked.defaultof<ImageContent> }
                        else
                            let! processed =
                                withImage block (fun image ->
                                    task {
                                        let encoding =
                                            if needsImage then
                                                task {
                                                    let! value =
                                                        runtime.CpuAsync("figure-encode", page, fun _ -> RasterCodec.EncodePng image)
                                                    let alt = if Geometry.isNull block.Image then "" else block.Image.AlternativeText
                                                    return
                                                        Some
                                                            { Data = value.Data
                                                              MediaType = value.MediaType
                                                              Width = value.Width
                                                              Height = value.Height
                                                              AlternativeText = alt }
                                                }
                                            else Task.FromResult None

                                        let interpretation =
                                            if needsInterpretation then
                                                task {
                                                    let! response =
                                                        callVision runtime services.Primary config.PrimaryVision page image
                                                            VisionRequestKind.Figure config.Languages
                                                    return Some response
                                                }
                                            else Task.FromResult None

                                        let embedded =
                                            if needsEmbeddedRecognition then
                                                task {
                                                    let! hypotheses =
                                                        runOcr runtime services config page image "embedded-image" [| "embedded-image" |] ImageProfile.Screenshot
                                                    let tokens = hypotheses |> Array.collect (fun hypothesis -> array hypothesis.Tokens)
                                                    let local = Layout.fromTokens tokens [||] [||] [| "embedded-image" |]
                                                    let! regions = detectHandwriting runtime services config page image local
                                                    let! handwriting =
                                                        if regions.Length = 0 then Task.FromResult([||])
                                                        else
                                                            task {
                                                                use preparedEmbedded =
                                                                    new PreparedPage(
                                                                        image.Retain(),
                                                                        image.Retain(),
                                                                        Transform.Identity,
                                                                        ImmutableArray<string>.Empty,
                                                                        ImageProfile.Screenshot)
                                                                let merged = mergeRegions regions
                                                                let! results =
                                                                    ExecutionRuntime.MapAsync(
                                                                        merged,
                                                                        runtime.Parallelism,
                                                                        fun region _ ->
                                                                            handwritingBlocks runtime services config page preparedEmbedded region)
                                                                return Array.concat results
                                                            }
                                                    let filtered =
                                                        local
                                                        |> Array.filter (fun b ->
                                                            regions |> Array.forall (fun r -> not (Geometry.containsCenter r b.Bounds)))
                                                    let scale =
                                                        Transform
                                                            .Scale(
                                                                block.Bounds.Width / float image.Width,
                                                                block.Bounds.Height / float image.Height)
                                                            .Then(Transform.Translation(block.Bounds.X, block.Bounds.Y))
                                                    return Array.append filtered handwriting |> Array.map (Geometry.transform scale)
                                                }
                                            else Task.FromResult block.Children

                                        do! ExecutionRuntime.Join(encoding, interpretation, embedded)
                                        let! encoded = encoding
                                        let! response = interpretation
                                        let! children = embedded
                                        let updated =
                                            { block with
                                                Image = encoded |> Option.defaultValue (Unchecked.defaultof<ImageContent>)
                                                Children = children }
                                        match response with
                                        | None -> return updated
                                        | Some r ->
                                            let p =
                                                Layout.mergeProvenance
                                                    [ updated.Provenance
                                                      { Elements.source "vision-primary" with ModelVersion = r.ModelVersion } ]
                                            let interpreted = { updated with Interpretation = r.Interpretation; Provenance = p }
                                            let structured =
                                                array r.Blocks
                                                |> Array.tryFind (fun b ->
                                                    not (Geometry.isNull b.Chart) || not (Geometry.isNull b.Diagram))
                                            match structured with
                                            | Some s ->
                                                return
                                                    { interpreted with
                                                        Type = s.Type
                                                        Chart = if Geometry.isNull block.Chart then s.Chart else block.Chart
                                                        Diagram = if Geometry.isNull block.Diagram then s.Diagram else block.Diagram }
                                            | None -> return interpreted
                                    })
                            return processed |> Option.defaultValue { block with Image = Unchecked.defaultof<ImageContent> }
                }

            let! blocks =
                ExecutionRuntime.MapAsync(
                    work.Blocks,
                    runtime.Parallelism,
                    fun block _ -> mapTree processFigure block)
            work.Blocks <- blocks
        }

    let private relationships (pages: Page[]) : ElementRelationship[] =
        let result = ResizeArray<ElementRelationship>()
        for page in pages do
            let all = page.Blocks |> Array.collect (fun b -> Geometry.descendants b |> Seq.toArray)
            for caption in all do
                if caption.Type = ElementType.Caption then
                    let target =
                        all
                        |> Array.filter (fun b -> b.Kind = "figure" || b.Kind = "table")
                        |> Array.map (fun b ->
                            let _, cy = Geometry.center caption.Bounds
                            let _, ty = Geometry.center b.Bounds
                            b, abs (cy - ty))
                        |> Array.sortBy snd
                        |> Array.tryHead
                    match target with
                    | Some(target, distance) when distance <= max 80.0 (target.Bounds.Height / 2.0 + 40.0) ->
                        result.Add { Type = RelationshipType.CaptionOf; From = caption.Id; To = target.Id }
                    | _ -> ()

        let columns (table: Block) =
            if table.Cells.Length = 0 then 0
            else table.Cells |> Array.map (fun c -> c.Column + c.ColumnSpan) |> Array.max

        for i in 1 .. pages.Length - 1 do
            let lastTable = pages[i - 1].Blocks |> Array.tryLast |> Option.filter (fun b -> b.Type = ElementType.Table)
            let firstTable = pages[i].Blocks |> Array.tryHead |> Option.filter (fun b -> b.Type = ElementType.Table)
            match lastTable, firstTable with
            | Some a, Some b when columns a = columns b && columns a > 0 ->
                result.Add { Type = RelationshipType.ContinuesTable; From = a.Id; To = b.Id }
            | _ -> ()
        result.ToArray()

    let private estimateMemory (config: HelixConfiguration) (kind: DocumentKind) (descriptor: PageDescriptor) =
        let scale = (policy kind).Scale config
        let pixels = max 1.0 (descriptor.Width * descriptor.Height * scale * scale)
        let bounded = min pixels (float config.MaxPagePixels)
        int64 (bounded * 4.0 * 5.0) + 1024L * 1024L

    let runAttempt
        (inference: InferenceRuntime)
        (context: ExtractionContext)
        (input: byte[])
        (supplied: PageImage[])
        (config: HelixConfiguration)
        (checkpoint: byte[])
        (cancellationToken: CancellationToken)
        : Task<HelixResult> =
        task {
            let runtime = new ExecutionRuntime(config.MaxDegreeOfParallelism, config.MaxMemoryBytes, cancellationToken, config.Trace)
            if config.TesseractEnabled && not (OcrEngineFactory.TesseractAvailable config) && not (isNull config.Trace) then
                config.Trace.Invoke(
                    { Stage = "tesseract-unavailable"
                      PageNumber = 0
                      QueueMilliseconds = 0.0
                      DurationMilliseconds = 0.0
                      ActiveCpuWorkers = 0 })
            let services = new Services(config, inference, context.Store, cancellationToken)
            let mutable source: IDocumentSource = Unchecked.defaultof<_>
            let mutable outcome: HelixResult = Unchecked.defaultof<_>
            try
                try
                    let budget = SecurityBudget(config)
                    let! opened =
                        runtime.CpuAsync(
                            "open-document",
                            0,
                            fun ct ->
                                if isNull supplied then
                                    Helix.Adapters.Sources.DocumentSources.Open(input, config, budget, runtime, ct)
                                else
                                    Helix.Adapters.Sources.ImageSource.OpenSupplied(supplied, config, budget, runtime, ct))
                    source <- opened
                    let parts =
                        if isNull supplied then [| input |]
                        else supplied |> Array.map (fun image -> image.Bytes)
                    let fingerprint = Checkpoint.fingerprint parts config
                    let valid = source.Pages |> Seq.map (fun p -> p.Number) |> Set.ofSeq
                    let records =
                        match context.Store with
                        | null ->
                            raise (HelixException(HelixErrorKind.StorageFailure, "The extraction store is not open."))
                        | value -> value
                    let journal = PageJournal(records)
                    let! manifest = records.GetAsync(StoreKeys.Manifest, StoreJson.Default.StoreManifest, runtime.Token)
                    if isNull (box manifest) then
                        let images =
                            if isNull supplied then null
                            else supplied |> Array.map (fun image -> StoredImage(image.PageNumber, image.Bytes, image.MediaType))
                        do! records.PutAsync("input", StoredInput(input, images), StoreJson.Default.StoredInput, runtime.Token)
                        do! records.PutAsync(StoreKeys.Manifest, StoreManifest(records.Id, fingerprint, DateTimeOffset.UtcNow, false), StoreJson.Default.StoreManifest, runtime.Token)
                    elif manifest.Fingerprint <> fingerprint then
                        raise (HelixException(HelixErrorKind.InvalidConfiguration, "Recovery data does not match the document or configuration."))

                    let restored = Checkpoint.restore checkpoint fingerprint valid
                    for page in restored do
                        let! exists = journal.RestoreAsync(page.Number, runtime.Token)
                        if not exists then
                            do! journal.CommitPageAsync(page, runtime.Token)
                            do! journal.CompleteAsync(page.Number, runtime.Token)
                    for descriptor in source.Pages do
                        let! _ = journal.RestoreAsync(descriptor.Number, runtime.Token)
                        ()
                    let document = source
                    let preprocessor = ImagePreprocessor(config, runtime)
                    let pipeline = PipelineStages<PageWork>(runtime, (fun work -> work.Dispose()))

                    let add name (action: PageWork -> Task) =
                        pipeline.Add(
                            name,
                            fun work ->
                                task {
                                    match context.StageHook with
                                    | null -> ()
                                    | hook -> do! hook.Invoke(name, document.Pages[work.Index].Number, runtime.Token)
                                    do! action work
                                } :> Task)
                        |> ignore

                    add "load" (fun work ->
                        task {
                            let! loaded = runtime.CpuAsync("load-page", work.Index + 1, fun ct -> document.LoadPage(work.Index, ct))
                            work.Source <- loaded
                            let render =
                                loaded.Recognition = RecognitionMode.Full
                                || (loaded.Recognition = RecognitionMode.Regions
                                    && (document.Kind = DocumentKind.Pdf || document.Kind = DocumentKind.Svg))
                            if render then
                                let! rendered =
                                    runtime.CpuAsync(
                                        "render-page",
                                        loaded.Descriptor.Number,
                                        fun ct -> document.RenderPage(work.Index, ct))
                                work.Rendered <- rendered
                        })

                    add "preprocess" (fun work ->
                        task {
                            if not (Geometry.isNull work.Rendered) then
                                let rendered = work.Rendered
                                let! prepared =
                                    runtime.CpuAsync(
                                        "preprocess",
                                        work.Source.Descriptor.Number,
                                        fun ct -> preprocessor.Prepare(rendered, document.Kind, ct))
                                work.Prepared <- prepared
                                rendered.Dispose()
                                work.Rendered <- Unchecked.defaultof<_>
                        })

                    add "recognize" (fun work ->
                        task {
                            let! recognized = recognize runtime services config work
                            work.Recognition <- recognized
                        })

                    add "fusion" (fun work ->
                        task {
                            let recognized = work.Recognition :?> Recognized
                            let! fused =
                                runtime.CpuAsync(
                                    "fusion",
                                    work.Source.Descriptor.Number,
                                    fun _ -> fusePage config work.Source recognized)
                            work.Blocks <- fused
                            work.Recognition <- null
                        })

                    add "figures" (fun work -> finishFigures runtime services config document.Kind work)

                    add "assemble" (fun work ->
                        task {
                            let descriptor = work.Source.Descriptor
                            let rules = policy document.Kind
                            let ordered =
                                if rules.KeepSourceOrder then work.Blocks
                                else ReadingOrder.order (fun (b: Block) -> b.Bounds) work.Blocks
                            let bounded =
                                ordered
                                |> Array.map (Geometry.mapBlock (Geometry.clamp descriptor.Width descriptor.Height))
                            let segmented =
                                if rules.SegmentConversation then Conversation.segment bounded descriptor.Width
                                else bounded
                            let page =
                                { Number = descriptor.Number
                                  Width = descriptor.Width
                                  Height = descriptor.Height
                                  Blocks = Fusion.identify descriptor.Number (Structure.assignIndent segmented) }
                            do! journal.CommitPageAsync(page, runtime.Token)
                            do! journal.CompleteAsync(page.Number, runtime.Token)
                            work.Result <- page
                        })

                    do!
                        pipeline.RunAsync(
                            (fun write ->
                                task {
                                    for descriptor in document.Pages do
                                        runtime.Token.ThrowIfCancellationRequested()
                                        if journal.IsCompleted descriptor.Number then ()
                                        else
                                            let estimate = estimateMemory config document.Kind descriptor
                                            let! lease = runtime.AdmitPageAsync estimate
                                            let work = new PageWork(descriptor.Index)
                                            work.Lease <- lease
                                            try
                                                do! write.Invoke(work)
                                            with ex ->
                                                work.Dispose()
                                                raise ex
                                }),
                            ignore)

                    match runtime.Failure with
                    | null -> ()
                    | error -> Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw()

                    cancellationToken.ThrowIfCancellationRequested()
                    let! pages =
                        task {
                            let values = ResizeArray<Page>()
                            for descriptor in document.Pages do
                                let! page = journal.LoadAsync(descriptor.Number, runtime.Token)
                                if isNull (box page) then
                                    raise (
                                        HelixException(
                                            HelixErrorKind.InternalFailure,
                                            sprintf "Page %d did not produce a result." descriptor.Number))
                                values.Add page
                            return values.ToArray()
                        }
                    let contextTokens =
                        if Geometry.isNull config.Embeddings || config.Embeddings.MaxContextTokens <= 0 then 128000
                        else config.Embeddings.MaxContextTokens
                    let! indexed = records.ContainsAsync(StoreKeys.Stage(0, "indexed"), runtime.Token)
                    let! units, lexemes, trigrams =
                        task {
                            if indexed then
                                let loadedUnits = ResizeArray<EmbeddingUnit>()
                                let loadedLexemes = ResizeArray<Lexeme>()
                                let loadedTrigrams = ResizeArray<Trigram>()
                                for page in pages do
                                    let! pageUnits = records.GetAsync(StoreKeys.Units page.Number, StoreJson.Default.EmbeddingUnitArray, runtime.Token)
                                    let! pageLexemes = records.GetAsync(StoreKeys.Lexemes page.Number, StoreJson.Default.LexemeArray, runtime.Token)
                                    let! pageTrigrams = records.GetAsync(StoreKeys.Trigrams page.Number, StoreJson.Default.TrigramArray, runtime.Token)
                                    if not (isNull pageUnits) then loadedUnits.AddRange pageUnits
                                    if not (isNull pageLexemes) then loadedLexemes.AddRange pageLexemes
                                    if not (isNull pageTrigrams) then loadedTrigrams.AddRange pageTrigrams
                                return loadedUnits.ToArray(), loadedLexemes.ToArray(), loadedTrigrams.ToArray()
                            else
                                let! pageUnits =
                                    ExecutionRuntime.MapAsync(
                                        pages,
                                        runtime.Parallelism,
                                        fun page _ ->
                                            runtime.CpuAsync(
                                                "units",
                                                page.Number,
                                                fun _ -> StructuralUnits.buildWith (TokenCount.resolve config) contextTokens page))
                                let! built =
                                    runtime.CpuAsync(
                                        "units",
                                        0,
                                        fun _ -> StructuralUnits.finishDocument (TokenCount.resolve config) contextTokens pages pageUnits)
                                let! lexemePages =
                                    ExecutionRuntime.MapAsync(
                                        pages,
                                        runtime.Parallelism,
                                        fun page _ ->
                                            runtime.CpuAsync(
                                                "lexemes",
                                                page.Number,
                                                fun _ ->
                                                    if config.GenerateLexemes then Lexer.analyze services.Lexicon config page
                                                    else [||]))
                                let! trigramPages =
                                    ExecutionRuntime.MapAsync(
                                        pages,
                                        runtime.Parallelism,
                                        fun page _ ->
                                            runtime.CpuAsync(
                                                "trigrams",
                                                page.Number,
                                                fun _ -> if config.GenerateTrigrams then Trigrams.generate page else [||]))
                                return built, Array.concat lexemePages, Array.concat trigramPages
                        }
                    let! embedded =
                        task {
                            match services.Embeddings with
                            | None -> return units
                            | Some client ->
                                let missing =
                                    units
                                    |> Array.exists (fun unit -> isNull unit.Vector || unit.Vector.Length = 0)
                                if units.Length = 0 || (indexed && not missing) then return units
                                else
                                    let batchSize =
                                        if Geometry.isNull config.Embeddings || config.Embeddings.BatchSize <= 0 then 16
                                        else config.Embeddings.BatchSize
                                    let dimensions =
                                        if Geometry.isNull config.Embeddings then 0
                                        else config.Embeddings.Dimensions
                                    let model =
                                        if Geometry.isNull config.Embeddings then ""
                                        else config.Embeddings.Model
                                    let vectors = Array.zeroCreate<float32[]> units.Length
                                    let mutable offset = 0
                                    while offset < units.Length do
                                        runtime.Token.ThrowIfCancellationRequested()
                                        let count = min batchSize (units.Length - offset)
                                        let texts = units[offset .. offset + count - 1] |> Array.map (fun unit -> unit.Text)
                                        let! batch = client.EmbedAsync(texts, runtime.Token)
                                        if batch.Length <> count then
                                            raise (HelixException(HelixErrorKind.EmbeddingEndpointFailure, "Embedding endpoint returned the wrong number of vectors."))
                                        for i in 0 .. count - 1 do
                                            vectors[offset + i] <- batch[i]
                                        offset <- offset + count
                                    return
                                        units
                                        |> Array.mapi (fun i unit ->
                                            { unit with
                                                Vector = vectors[i]
                                                Dimensions = dimensions
                                                Model = model })
                        }
                    let grouped (items: 'T[]) (pageOf: 'T -> int) =
                        items
                        |> Array.groupBy pageOf
                        |> dict
                    let pageItems (table: IDictionary<int, 'T[]>) number =
                        match table.TryGetValue number with
                        | true, values -> values
                        | _ -> [||]
                    if not indexed then
                        let unitsByPage = grouped embedded (fun unit -> unit.PageNumber)
                        let lexemesByPage = grouped lexemes (fun lexeme -> lexeme.PageNumber)
                        let trigramsByPage = grouped trigrams (fun trigram -> trigram.PageNumber)
                        for page in pages do
                            do! records.PutAsync(StoreKeys.Units page.Number, pageItems unitsByPage page.Number, StoreJson.Default.EmbeddingUnitArray, runtime.Token)
                            do! records.PutAsync(StoreKeys.Lexemes page.Number, pageItems lexemesByPage page.Number, StoreJson.Default.LexemeArray, runtime.Token)
                            do! records.PutAsync(StoreKeys.Trigrams page.Number, pageItems trigramsByPage page.Number, StoreJson.Default.TrigramArray, runtime.Token)
                        do! records.PutAsync(StoreKeys.Stage(0, "indexed"), "committed", StoreJson.Default.String, runtime.Token)
                    elif embedded <> units then
                        let unitsByPage = grouped embedded (fun unit -> unit.PageNumber)
                        for page in pages do
                            do! records.PutAsync(StoreKeys.Units page.Number, pageItems unitsByPage page.Number, StoreJson.Default.EmbeddingUnitArray, runtime.Token)
                    context.Format <- document.Format
                    context.PageCount <- pages.Length
                    do! records.FlushAsync(runtime.Token)
                    if context.Materialize then
                        let! telemetry = records.ReadAllAsync("telemetry/", StoreJson.Default.InferenceTelemetry, runtime.Token)
                        let! recovery = records.ReadAllAsync("recovery/", StoreJson.Default.RecoveryEvent, runtime.Token)
                        outcome <-
                            { Document =
                                { Format = document.Format
                                  Pages = pages
                                  Relationships = relationships pages
                                  Embeddings = embedded
                                  Lexemes = lexemes
                                  Trigrams = trigrams
                                  Inference = telemetry
                                  Recovery = recovery
                                  CallbackFailures = services.CallbackFailures }
                              Error = Unchecked.defaultof<HelixError> }
                    else
                        outcome <-
                            { Document =
                                { Format = document.Format
                                  Pages = [||]
                                  Relationships = [||]
                                  Embeddings = [||]
                                  Lexemes = [||]
                                  Trigrams = [||]
                                  Inference = [||]
                                  Recovery = [||]
                                  CallbackFailures = services.CallbackFailures }
                              Error = Unchecked.defaultof<HelixError> }
                with ex ->
                    let actual =
                        match runtime.Failure with
                        | null -> ex
                        | failure -> failure
                    let kind, message = Errors.classifyOrInternal actual
                    outcome <-
                        { Document = Unchecked.defaultof<HelixDocument>
                          Error = { Kind = kind; Message = message; Checkpoint = [||]; RecoveryId = "" } }
            finally
                if not (obj.ReferenceEquals(source, null)) then source.Dispose()
                (services :> IDisposable).Dispose()
                runtime.Dispose()
            return outcome
        }

    let private closeStore (store: RecordStore) (delete: bool) : Task =
        task {
            if delete then do! store.DeleteStoreAsync()
            else do! store.DisposeAsync()
        }

    /// Runs an extraction, restarting from committed storage after recoverable internal faults.
    let runWith
        (inference: InferenceRuntime)
        (context: ExtractionContext)
        (input: byte[])
        (supplied: PageImage[])
        (config: HelixConfiguration)
        (checkpoint: byte[])
        (cancellationToken: CancellationToken)
        : Task<HelixResult> =
        task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            if config.Resilience.ExtractionDeadline.HasValue then
                deadline.CancelAfter(config.Resilience.ExtractionDeadline.Value)

            let mutable store : RecordStore = Unchecked.defaultof<_>
            let mutable result : HelixResult = Unchecked.defaultof<_>
            try
                try
                    do! RecordStore.RemoveExpiredAsync(config.Storage, deadline.Token)
                    let! opened =
                        if String.IsNullOrEmpty context.RecoveryId then
                            RecordStore.CreateAsync(config.Storage, deadline.Token)
                        else
                            RecordStore.OpenAsync(config.Storage, context.RecoveryId, deadline.Token)
                    store <- opened
                    context.Store <- opened

                    let mutable finished = false
                    while not finished do
                        let! attempt = runAttempt inference context input supplied config checkpoint deadline.Token
                        if attempt.Succeeded then
                            result <- attempt
                            finished <- true
                        else
                            let kind =
                                if deadline.IsCancellationRequested && not cancellationToken.IsCancellationRequested then
                                    HelixErrorKind.DeadlineExceeded
                                else attempt.Error.Kind
                            let action = RecoveryPolicy.For kind
                            if action = RecoveryAction.Retry
                               && context.Attempt < config.Resilience.RecoveryAttempts
                               && not deadline.IsCancellationRequested then
                                context.Attempt <- context.Attempt + 1
                                let sequence = Interlocked.Increment(&context.RecoverySequence)
                                let event =
                                    { Stage = "extraction"
                                      PageNumber = 0
                                      Attempt = context.Attempt
                                      Action = "restart-from-committed-state"
                                      Reason = attempt.Error.Message }
                                do! store.PutAsync(StoreKeys.Recovery sequence, event, StoreJson.Default.RecoveryEvent, CancellationToken.None)
                                do! Task.Delay(TimeSpan.FromMilliseconds(float (50 * context.Attempt)), deadline.Token)
                            else
                                let retain =
                                    action <> RecoveryAction.Stop
                                    || not (String.IsNullOrEmpty context.RecoveryId)
                                let! saved =
                                    task {
                                        if retain then
                                            try
                                                let! manifest = store.GetAsync(StoreKeys.Manifest, StoreJson.Default.StoreManifest, CancellationToken.None)
                                                if isNull (box manifest) then return [||]
                                                else return! Checkpoint.serializeFromStore store manifest.Fingerprint
                                            with :? HelixException -> return [||]
                                        else return [||]
                                    }
                                result <-
                                    { Document = Unchecked.defaultof<HelixDocument>
                                      Error =
                                        { Kind = kind
                                          Message =
                                            if kind = HelixErrorKind.DeadlineExceeded then "The extraction deadline was exceeded."
                                            else attempt.Error.Message
                                          Checkpoint = saved
                                          RecoveryId = if retain then store.Id else "" } }
                                finished <- true

                    if result.Succeeded then
                        let! manifest = store.GetAsync(StoreKeys.Manifest, StoreJson.Default.StoreManifest, CancellationToken.None)
                        do! store.PutAsync(StoreKeys.Manifest, StoreManifest(store.Id, manifest.Fingerprint, manifest.CreatedAt, true), StoreJson.Default.StoreManifest, CancellationToken.None)
                        do! store.FlushAsync(CancellationToken.None)
                        if context.KeepStoreOpen then
                            context.Extraction <-
                                new HelixExtraction(
                                    store,
                                    context.Format,
                                    context.PageCount,
                                    config.Storage.RetainAfterSuccess)
                        else
                            do! closeStore store (not config.Storage.RetainAfterSuccess)
                    else
                        let retain = not (String.IsNullOrEmpty result.Error.RecoveryId)
                        if retain then
                            try
                                do! store.FlushAsync(CancellationToken.None)
                            with :? HelixException -> ()
                        do! closeStore store (not retain)
                with ex ->
                    let kind =
                        if deadline.IsCancellationRequested && not cancellationToken.IsCancellationRequested then
                            HelixErrorKind.DeadlineExceeded
                        else RecoveryPolicy.Classify ex
                    let retain =
                        not (obj.ReferenceEquals(store, null))
                        && (RecoveryPolicy.For kind <> RecoveryAction.Stop || not (String.IsNullOrEmpty context.RecoveryId))
                    if not (obj.ReferenceEquals(store, null)) then
                        try
                            do! closeStore store (not retain)
                        with :? HelixException -> ()
                    result <-
                        { Document = Unchecked.defaultof<HelixDocument>
                          Error =
                            { Kind = kind
                              Message = ex.Message
                              Checkpoint = [||]
                              RecoveryId = if retain then store.Id else "" } }
            finally
                ()
            return result
        }

    let run
        (inference: InferenceRuntime)
        (input: byte[])
        (supplied: PageImage[])
        (config: HelixConfiguration)
        (checkpoint: byte[])
        (cancellationToken: CancellationToken)
        : Task<HelixResult> =
        runWith inference (ExtractionContext()) input supplied config checkpoint cancellationToken
