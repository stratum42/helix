namespace rec Helix

open System
open System.Collections.Frozen
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks

type ImageProfile =
    | Auto = 0
    | Photo = 1
    | Screenshot = 2

[<CLIMutable>]
type InkColorMask =
    { Name: string
      Red: byte
      Green: byte
      Blue: byte
      Tolerance: int }

/// Diagnostic event emitted during an extraction. Contains no document content or credentials.
[<CLIMutable>]
type ExecutionTrace =
    { Stage: string
      PageNumber: int
      QueueMilliseconds: float
      DurationMilliseconds: float
      ActiveCpuWorkers: int }

/// Size and expansion limits applied while a document is opened.
[<CLIMutable>]
type ZipBombLimits =
    { MaxCompressedBytes: int64
      MaxUncompressedBytes: int64
      MaxExpansionRatio: float
      MaxNestingDepth: int
      MaxEntryCount: int }

    static member Default =
        { MaxCompressedBytes = 50L * 1024L * 1024L
          MaxUncompressedBytes = 200L * 1024L * 1024L
          MaxExpansionRatio = 100.0
          MaxNestingDepth = 3
          MaxEntryCount = 10000 }

/// Per-endpoint image sizing. Primary and secondary endpoints may differ.
[<CLIMutable>]
type VisionImageSettings =
    { MaxWidth: Nullable<int>
      MaxHeight: Nullable<int>
      MaxPixels: Nullable<int>
      MaxEncodedBytes: Nullable<int>
      Format: string
      Quality: int
      QualityFloor: int
      LongEdge: Nullable<int> }

    static member Default =
        { MaxWidth = Nullable()
          MaxHeight = Nullable()
          MaxPixels = Nullable 4_000_000
          MaxEncodedBytes = Nullable(4 * 1024 * 1024)
          Format = "png"
          Quality = 85
          QualityFloor = 40
          LongEdge = Nullable 1600 }

/// OpenAI-compatible chat-completions endpoint. Base URL, key, and model are caller-supplied.
[<CLIMutable>]
type VisionEndpoint =
    { BaseUrl: string
      ApiKey: string
      ApiKeyEnvironmentVariable: string
      Model: string
      Image: VisionImageSettings
      Timeout: TimeSpan
      RetryLimit: int }

    static member Default =
        { BaseUrl = ""
          ApiKey = ""
          ApiKeyEnvironmentVariable = ""
          Model = ""
          Image = VisionImageSettings.Default
          Timeout = TimeSpan.FromSeconds 60.0
          RetryLimit = 2 }

[<CLIMutable>]
type PageImage =
    { PageNumber: int
      Bytes: byte[]
      MediaType: string }

/// Caller-supplied OpenAI-compatible embedding endpoint. Vectors are requested only when BaseUrl and Model are set.
[<CLIMutable>]
type EmbeddingEndpoint =
    { BaseUrl: string
      ApiKey: string
      ApiKeyEnvironmentVariable: string
      Model: string
      Dimensions: int
      MaxContextTokens: int
      BatchSize: int
      Timeout: TimeSpan
      TokenizerPath: string
      TokenCounter: Func<string, int> }

    static member Default =
        { BaseUrl = ""
          ApiKey = ""
          ApiKeyEnvironmentVariable = ""
          Model = ""
          Dimensions = 2048
          MaxContextTokens = 128000
          BatchSize = 16
          Timeout = TimeSpan.FromSeconds 60.0
          TokenizerPath = ""
          TokenCounter = Unchecked.defaultof<Func<string, int>> }

/// Disk store used for checkpoints, recovery, and ExtractStoredAsync.
[<CLIMutable>]
type StorageSettings =
    { Directory: string
      MaxDiskBytes: int64
      RetainAfterSuccess: bool
      RetentionPeriod: TimeSpan }

    static member Default =
        { Directory = IO.Path.Combine(IO.Path.GetTempPath(), "helix")
          MaxDiskBytes = 10L * 1024L * 1024L * 1024L
          RetainAfterSuccess = false
          RetentionPeriod = TimeSpan.FromDays 7.0 }

/// Retry, circuit-breaker, recovery, and deadline settings for one extraction.
[<CLIMutable>]
type ResilienceSettings =
    { RetryLimit: int
      InitialRetryDelay: TimeSpan
      MaxRetryDelay: TimeSpan
      CircuitFailureThreshold: int
      CircuitOpenDuration: TimeSpan
      RecoveryAttempts: int
      ExtractionDeadline: Nullable<TimeSpan> }

    static member Default =
        { RetryLimit = 2
          InitialRetryDelay = TimeSpan.FromMilliseconds 200.0
          MaxRetryDelay = TimeSpan.FromSeconds 10.0
          CircuitFailureThreshold = 5
          CircuitOpenDuration = TimeSpan.FromSeconds 30.0
          RecoveryAttempts = 2
          ExtractionDeadline = Nullable() }

/// Extraction settings. Load validates a helix.json file. Extraction validates the configuration again.
[<CLIMutable>]
type HelixConfiguration =
    { PrimaryVision: VisionEndpoint
      SecondaryVision: VisionEndpoint
      Limits: ZipBombLimits
      RasterizationDpi: int
      MaxPagePixels: int
      ProgrammaticOcrEnabled: bool
      TesseractEnabled: bool
      TessDataPath: string
      TesseractLanguage: string
      InterpretFigures: bool
      ContainsHandwriting: bool
      ContainsSpecializedNotation: bool
      MaxDegreeOfParallelism: int
      CustomSystemPrompt: string
      SecondaryDisagreementThreshold: float
      MinimumNativeTextLength: int
      ImageProfile: ImageProfile
      Languages: string[]
      AdditionalVocabulary: string[]
      InkColors: InkColorMask[]
      DetectHandwriting: bool
      IncludeFigureImages: Nullable<bool>
      MaxMemoryBytes: int64
      MaxPages: int
      Trace: Action<ExecutionTrace>
      Embeddings: EmbeddingEndpoint
      GenerateLexemes: bool
      GenerateTrigrams: bool
      Storage: StorageSettings
      Resilience: ResilienceSettings
      InferenceTelemetry: Action<InferenceTelemetry> }

    /// <summary>Largest helix.json file accepted by <see cref="Load"/> and <see cref="LoadAsync(string, CancellationToken)"/>.</summary>
    static member MaxFileBytes = ConfigurationJson.maxFileBytes

    static member Default =
        { PrimaryVision = Unchecked.defaultof<VisionEndpoint>
          SecondaryVision = Unchecked.defaultof<VisionEndpoint>
          Limits = ZipBombLimits.Default
          RasterizationDpi = 200
          MaxPagePixels = 20_000_000
          ProgrammaticOcrEnabled = true
          TesseractEnabled = true
          TessDataPath = null
          TesseractLanguage = "eng"
          InterpretFigures = false
          ContainsHandwriting = false
          ContainsSpecializedNotation = false
          MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount)
          CustomSystemPrompt = null
          SecondaryDisagreementThreshold = 0.35
          MinimumNativeTextLength = 20
          ImageProfile = ImageProfile.Auto
          Languages = [||]
          AdditionalVocabulary = [||]
          InkColors = [||]
          DetectHandwriting = true
          IncludeFigureImages = Nullable()
          MaxMemoryBytes = 1024L * 1024L * 1024L
          MaxPages = 2000
          Trace = null
          Embeddings = Unchecked.defaultof<EmbeddingEndpoint>
          GenerateLexemes = true
          GenerateTrigrams = true
          Storage = StorageSettings.Default
          Resilience = ResilienceSettings.Default
          InferenceTelemetry = null }

    /// <summary>Reads helix.json and returns a mutable configuration that callers may override.</summary>
    static member Load(path: string) : HelixConfiguration =
        ConfigurationBinder.fromBytes (ConfigurationJson.readFile path) true

    /// <summary>Reads helix.json from a stream and returns a mutable configuration that callers may override.</summary>
    static member Load(stream: Stream) : HelixConfiguration =
        ConfigurationBinder.fromBytes (ConfigurationJson.readStream stream) true

    /// <summary>Reads helix.json asynchronously and returns a mutable configuration that callers may override.</summary>
    static member LoadAsync(path: string, cancellationToken: CancellationToken) : Task<HelixConfiguration> =
        task {
            let! bytes = ConfigurationJson.readFileAsync path cancellationToken
            return ConfigurationBinder.fromBytes bytes true
        }

    /// <summary>Reads helix.json asynchronously from a stream and returns a mutable configuration that callers may override.</summary>
    static member LoadAsync(stream: Stream, cancellationToken: CancellationToken) : Task<HelixConfiguration> =
        task {
            let! bytes = ConfigurationJson.readStreamAsync stream cancellationToken
            return ConfigurationBinder.fromBytes bytes true
        }

    /// <summary>Resolves API keys, validates every setting, and returns an independent copy.</summary>
    static member Validate(configuration: HelixConfiguration) : HelixConfiguration =
        ConfigurationBinder.validate configuration

/// Binding, key resolution, and validation for <see cref="HelixConfiguration"/>.
module internal ConfigurationBinder =
    let private invalid = ConfigurationJson.invalid
    let private require = ConfigurationJson.require
    let private isBlank = ConfigurationJson.isBlank

    let private allowedDimensions =
        HashSet<int>([| 256; 512; 768; 1024; 1536; 2048 |])

    let private imageProfiles =
        Dictionary<string, ImageProfile>(StringComparer.OrdinalIgnoreCase)
        |> fun d ->
            d["auto"] <- ImageProfile.Auto
            d["photo"] <- ImageProfile.Photo
            d["screenshot"] <- ImageProfile.Screenshot
            d.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)

    let private imageFormats =
        HashSet<string>([| "png"; "jpeg"; "jpg"; "webp" |], StringComparer.OrdinalIgnoreCase)

    let private environmentName = Regex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant ||| RegexOptions.Compiled)

    let private isNull (value: 'T) = obj.ReferenceEquals(value, null)

    let private copyArray (values: 'T[]) = if isNull values then [||] else Array.copy values

    let private cloneImage (image: VisionImageSettings) =
        if isNull image then VisionImageSettings.Default
        else
            { MaxWidth = image.MaxWidth
              MaxHeight = image.MaxHeight
              MaxPixels = image.MaxPixels
              MaxEncodedBytes = image.MaxEncodedBytes
              Format = image.Format
              Quality = image.Quality
              QualityFloor = image.QualityFloor
              LongEdge = image.LongEdge }

    let private cloneVision (endpoint: VisionEndpoint) =
        if isNull endpoint then Unchecked.defaultof<VisionEndpoint>
        else
            { endpoint with Image = cloneImage endpoint.Image }

    let private cloneEmbedding (endpoint: EmbeddingEndpoint) =
        if isNull endpoint then Unchecked.defaultof<EmbeddingEndpoint>
        else endpoint

    let private cloneLimits (limits: ZipBombLimits) =
        if isNull limits then ZipBombLimits.Default else limits

    let private cloneStorage (storage: StorageSettings) =
        if isNull storage then StorageSettings.Default else storage

    let private cloneResilience (resilience: ResilienceSettings) =
        if isNull resilience then ResilienceSettings.Default else resilience

    let private cloneMask (mask: InkColorMask) =
        if isNull mask then mask
        else
            { Name = mask.Name
              Red = mask.Red
              Green = mask.Green
              Blue = mask.Blue
              Tolerance = mask.Tolerance }

    let clone (configuration: HelixConfiguration) =
        let c = if isNull configuration then HelixConfiguration.Default else configuration
        { c with
            PrimaryVision = cloneVision c.PrimaryVision
            SecondaryVision = cloneVision c.SecondaryVision
            Limits = cloneLimits c.Limits
            Languages = copyArray c.Languages
            AdditionalVocabulary = copyArray c.AdditionalVocabulary
            InkColors = copyArray c.InkColors |> Array.map cloneMask
            Embeddings = cloneEmbedding c.Embeddings
            Storage = cloneStorage c.Storage
            Resilience = cloneResilience c.Resilience }

    let private rejectUserInfo (name: string) (uri: Uri) =
        require (isBlank uri.UserInfo) (name + " base URL must not contain credentials.")

    let private requireHttpUrl (name: string) (url: string) =
        let mutable uri = Unchecked.defaultof<Uri>
        require
            (not (isBlank url)
             && Uri.TryCreate(url, UriKind.Absolute, &uri)
             && (uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps))
            (name + " base URL must be an absolute HTTP or HTTPS URL.")
        rejectUserInfo name uri

    let private requireEnvironmentName (name: string) (variable: string) =
        require (environmentName.IsMatch variable) (name + " API key environment variable name is invalid.")

    let private readEnvironment (name: string) (variable: string) =
        requireEnvironmentName name variable
        let value = Environment.GetEnvironmentVariable variable
        require (not (isBlank value)) (name + " API key environment variable '" + variable + "' is not set.")
        value

    /// File rule: apiKey and apiKeyEnvironmentVariable are mutually exclusive.
    let private resolveFileKey (name: string) (apiKey: string) (variable: string) =
        let hasKey = not (isBlank apiKey)
        let hasVariable = not (isBlank variable)
        let resolvers =
            dict
                [ (false, false), fun () -> ""
                  (true, false), fun () -> apiKey
                  (false, true), fun () -> readEnvironment name variable
                  (true, true), fun () -> invalid (name + " must specify either apiKey or apiKeyEnvironmentVariable.") ]
            |> fun d -> d.ToFrozenDictionary()
        resolvers[(hasKey, hasVariable)]()

    /// Runtime rule: an explicit apiKey wins; otherwise the named environment variable is read.
    let resolveRuntimeKey (name: string) (apiKey: string) (variable: string) =
        let hasKey = not (isBlank apiKey)
        let hasVariable = not (isBlank variable)
        let resolvers =
            dict
                [ (true, false), fun () -> apiKey
                  (true, true), fun () -> apiKey
                  (false, true), fun () -> readEnvironment name variable
                  (false, false), fun () -> "" ]
            |> fun d -> d.ToFrozenDictionary()
        resolvers[(hasKey, hasVariable)]()

    let private resolveVisionFile (name: string) (endpoint: VisionEndpoint) =
        if isNull endpoint then endpoint
        else
            { endpoint with
                ApiKey = resolveFileKey name endpoint.ApiKey endpoint.ApiKeyEnvironmentVariable
                Image = cloneImage endpoint.Image }

    let private resolveEmbeddingFile (endpoint: EmbeddingEndpoint) =
        if isNull endpoint then endpoint
        else
            { endpoint with ApiKey = resolveFileKey "Embedding" endpoint.ApiKey endpoint.ApiKeyEnvironmentVariable }

    let resolveRuntimeKeys (configuration: HelixConfiguration) =
        let vision (name: string) (endpoint: VisionEndpoint) =
            if isNull endpoint then endpoint
            else
                { endpoint with
                    ApiKey = resolveRuntimeKey name endpoint.ApiKey endpoint.ApiKeyEnvironmentVariable
                    Image = cloneImage endpoint.Image }
        { configuration with
            PrimaryVision = vision "Primary vision" configuration.PrimaryVision
            SecondaryVision = vision "Secondary vision" configuration.SecondaryVision
            Embeddings =
                if isNull configuration.Embeddings then configuration.Embeddings
                else
                    { configuration.Embeddings with
                        ApiKey = resolveRuntimeKey "Embedding" configuration.Embeddings.ApiKey configuration.Embeddings.ApiKeyEnvironmentVariable } }

    let private positive (name: string) (value: Nullable<int>) =
        require (not value.HasValue || value.Value > 0) (name + " must be positive.")

    let private validateImage (name: string) (image: VisionImageSettings) =
        let image = cloneImage image
        positive (name + " maximum image width") image.MaxWidth
        positive (name + " maximum image height") image.MaxHeight
        positive (name + " maximum image pixels") image.MaxPixels
        positive (name + " maximum encoded image bytes") image.MaxEncodedBytes
        positive (name + " image long edge") image.LongEdge
        let format = if isNull image.Format then "" else image.Format.Trim().ToLowerInvariant()
        require (imageFormats.Contains format) (name + " image format must be png, jpeg, or webp.")
        require (image.Quality >= 1 && image.Quality <= 100) (name + " image quality must be between 1 and 100.")
        require (image.QualityFloor >= 1 && image.QualityFloor <= image.Quality) (name + " image quality floor must be between 1 and the configured quality.")
        { image with Format = format }

    let private validateVision (name: string) (endpoint: VisionEndpoint) =
        if isNull endpoint then endpoint
        else
            requireHttpUrl name endpoint.BaseUrl
            require (not (isBlank endpoint.Model)) (name + " model is required.")
            require (endpoint.Timeout > TimeSpan.Zero) (name + " timeout must be positive.")
            require (endpoint.RetryLimit >= 0 && endpoint.RetryLimit <= 10) (name + " retry limit must be between 0 and 10.")
            if not (isBlank endpoint.ApiKeyEnvironmentVariable) then
                requireEnvironmentName name endpoint.ApiKeyEnvironmentVariable
            { endpoint with Image = validateImage name endpoint.Image }

    let private validateTokenizer (endpoint: EmbeddingEndpoint) =
        if not (isBlank endpoint.TokenizerPath) then
            require (IO.File.Exists endpoint.TokenizerPath) "Tokenizer file was not found."
            let length = IO.FileInfo(endpoint.TokenizerPath).Length
            require (length > 0L && length <= 32L * 1024L * 1024L) "Tokenizer file must be between 1 byte and 32 MiB."

    let private embeddingConfigured (endpoint: EmbeddingEndpoint) =
        not (isNull endpoint) && not (isBlank endpoint.BaseUrl)

    let private validateEmbedding (endpoint: EmbeddingEndpoint) =
        if not (embeddingConfigured endpoint) then
            if isNull endpoint then endpoint
            else
                require (allowedDimensions.Contains endpoint.Dimensions) "Embedding dimensions must be 256, 512, 768, 1024, 1536, or 2048."
                require (endpoint.MaxContextTokens >= 1 && endpoint.MaxContextTokens <= 128000) "Embedding context limit must be between 1 and 128000."
                require (endpoint.BatchSize >= 1 && endpoint.BatchSize <= 256) "Embedding batch size must be between 1 and 256."
                require (endpoint.Timeout > TimeSpan.Zero) "Embedding timeout must be positive."
                validateTokenizer endpoint
                endpoint
        else
            requireHttpUrl "Embedding" endpoint.BaseUrl
            require (not (isBlank endpoint.Model)) "Embedding model is required."
            require (allowedDimensions.Contains endpoint.Dimensions) "Embedding dimensions must be 256, 512, 768, 1024, 1536, or 2048."
            require (endpoint.MaxContextTokens >= 1 && endpoint.MaxContextTokens <= 128000) "Embedding context limit must be between 1 and 128000."
            require (endpoint.BatchSize >= 1 && endpoint.BatchSize <= 256) "Embedding batch size must be between 1 and 256."
            require (endpoint.Timeout > TimeSpan.Zero) "Embedding timeout must be positive."
            validateTokenizer endpoint
            if not (isBlank endpoint.ApiKeyEnvironmentVariable) then
                requireEnvironmentName "Embedding" endpoint.ApiKeyEnvironmentVariable
            endpoint

    let private validateStorage (storage: StorageSettings) =
        let storage = cloneStorage storage
        require (not (isBlank storage.Directory)) "Storage directory is required."
        require (storage.MaxDiskBytes > 0L) "Storage disk quota must be positive."
        require (storage.RetentionPeriod >= TimeSpan.Zero) "Storage retention period cannot be negative."
        storage

    let private validateResilience (resilience: ResilienceSettings) =
        let resilience = cloneResilience resilience
        require (resilience.RetryLimit >= 0 && resilience.RetryLimit <= 10) "Retry limit must be between 0 and 10."
        require (resilience.InitialRetryDelay > TimeSpan.Zero) "Initial retry delay must be positive."
        require (resilience.MaxRetryDelay >= resilience.InitialRetryDelay) "Maximum retry delay must be at least the initial retry delay."
        require (resilience.CircuitFailureThreshold >= 1 && resilience.CircuitFailureThreshold <= 100) "Circuit failure threshold must be between 1 and 100."
        require (resilience.CircuitOpenDuration > TimeSpan.Zero) "Circuit open duration must be positive."
        require (resilience.RecoveryAttempts >= 0 && resilience.RecoveryAttempts <= 10) "Recovery attempts must be between 0 and 10."
        require
            (not resilience.ExtractionDeadline.HasValue || resilience.ExtractionDeadline.Value > TimeSpan.Zero)
            "Extraction deadline must be positive when set."
        resilience

    let private supportedLanguages =
        [| "bg"; "hr"; "cs"; "da"; "nl"; "en"; "et"; "fi"; "fr"; "de"; "el"; "hu"
           "ga"; "it"; "lv"; "lt"; "mt"; "pl"; "pt"; "ro"; "sk"; "sl"; "es"; "sv" |]
        |> fun codes -> codes.ToFrozenDictionary((fun x -> x), StringComparer.OrdinalIgnoreCase)

    let normalizeLanguage (language: string) =
        require (not (isBlank language)) "Language codes cannot be empty."
        let parts = language.Trim().Replace('_', '-').Split('-')
        let primary = parts[0].ToLowerInvariant()
        require (supportedLanguages.ContainsKey primary) ("Unsupported language: " + language)
        primary

    let validate (input: HelixConfiguration) : HelixConfiguration =
        let c = resolveRuntimeKeys (clone input)
        let limits = cloneLimits c.Limits
        require (limits.MaxCompressedBytes > 0L && limits.MaxUncompressedBytes > 0L) "Size limits must be positive."
        require (Double.IsFinite limits.MaxExpansionRatio && limits.MaxExpansionRatio >= 1.0) "Expansion ratio must be finite and at least 1."
        require (limits.MaxNestingDepth >= 0 && limits.MaxNestingDepth <= 32) "Nesting depth must be between 0 and 32."
        require (limits.MaxEntryCount > 0) "Entry count limit must be positive."
        require (c.RasterizationDpi >= 36 && c.RasterizationDpi <= 1200) "Rasterization DPI must be between 36 and 1200."
        require (c.MaxPagePixels > 0 && c.MaxPagePixels <= 100_000_000) "Maximum page pixels must be between 1 and 100000000."
        require (c.MaxDegreeOfParallelism >= 1 && c.MaxDegreeOfParallelism <= 256) "Parallelism must be between 1 and 256."
        require (c.MaxMemoryBytes > 0L) "Memory budget must be positive."
        require (c.MaxPages > 0) "Maximum pages must be positive."
        require (Enum.IsDefined(typeof<ImageProfile>, c.ImageProfile)) "Unknown image profile."
        require
            (Double.IsFinite c.SecondaryDisagreementThreshold
             && c.SecondaryDisagreementThreshold >= 0.0
             && c.SecondaryDisagreementThreshold <= 1.0)
            "Disagreement threshold must be between 0 and 1."
        require (c.MinimumNativeTextLength >= 0) "Minimum native text length cannot be negative."
        if not (isBlank c.TessDataPath) then
            require (Directory.Exists c.TessDataPath) "Tesseract tessdata directory is missing."
        let masks = copyArray c.InkColors
        for mask in masks do
            require (not (isNull mask)) "Ink color masks cannot contain null."
            require (mask.Tolerance >= 0 && mask.Tolerance <= 255) "Ink color tolerance must be between 0 and 255."
        { c with
            PrimaryVision = validateVision "Primary vision" c.PrimaryVision
            SecondaryVision = validateVision "Secondary vision" c.SecondaryVision
            Limits = limits
            Languages = copyArray c.Languages |> Array.map normalizeLanguage |> Array.distinct
            AdditionalVocabulary = copyArray c.AdditionalVocabulary
            InkColors = masks
            Embeddings = validateEmbedding c.Embeddings
            Storage = validateStorage c.Storage
            Resilience = validateResilience c.Resilience }

    let private applyImage (path: string) (current: VisionImageSettings) (element: JsonElement) =
        if element.ValueKind = JsonValueKind.Null then VisionImageSettings.Default
        else
            let mutable image = cloneImage current
            let fields =
                dict
                    [ "maxWidth", fun v -> image <- { image with MaxWidth = ConfigurationJson.readNullableInt32 (path + ".maxWidth") v }
                      "maxHeight", fun v -> image <- { image with MaxHeight = ConfigurationJson.readNullableInt32 (path + ".maxHeight") v }
                      "maxPixels", fun v -> image <- { image with MaxPixels = ConfigurationJson.readNullableInt32 (path + ".maxPixels") v }
                      "maxEncodedBytes", fun v -> image <- { image with MaxEncodedBytes = ConfigurationJson.readNullableInt32 (path + ".maxEncodedBytes") v }
                      "format", fun v -> image <- { image with Format = ConfigurationJson.readString (path + ".format") v }
                      "quality", fun v -> image <- { image with Quality = ConfigurationJson.readInt32 (path + ".quality") v }
                      "qualityFloor", fun v -> image <- { image with QualityFloor = ConfigurationJson.readInt32 (path + ".qualityFloor") v }
                      "longEdge", fun v -> image <- { image with LongEdge = ConfigurationJson.readNullableInt32 (path + ".longEdge") v } ]
                |> fun d -> d.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)
            ConfigurationJson.applyObject path element fields
            image

    let private applyVision (path: string) (element: JsonElement) =
        if element.ValueKind = JsonValueKind.Null then Unchecked.defaultof<VisionEndpoint>
        else
            let mutable endpoint = VisionEndpoint.Default
            let fields =
                dict
                    [ "baseUrl", fun v -> endpoint <- { endpoint with BaseUrl = ConfigurationJson.readString (path + ".baseUrl") v }
                      "apiKey", fun v -> endpoint <- { endpoint with ApiKey = ConfigurationJson.readOptionalString (path + ".apiKey") v }
                      "apiKeyEnvironmentVariable", fun v -> endpoint <- { endpoint with ApiKeyEnvironmentVariable = ConfigurationJson.readOptionalString (path + ".apiKeyEnvironmentVariable") v }
                      "model", fun v -> endpoint <- { endpoint with Model = ConfigurationJson.readString (path + ".model") v }
                      "image", fun v -> endpoint <- { endpoint with Image = applyImage (path + ".image") endpoint.Image v }
                      "timeout", fun v -> endpoint <- { endpoint with Timeout = ConfigurationJson.readTimeSpan (path + ".timeout") v }
                      "retryLimit", fun v -> endpoint <- { endpoint with RetryLimit = ConfigurationJson.readInt32 (path + ".retryLimit") v } ]
                |> fun d -> d.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)
            ConfigurationJson.applyObject path element fields
            endpoint

    let private applyEmbedding (element: JsonElement) =
        if element.ValueKind = JsonValueKind.Null then Unchecked.defaultof<EmbeddingEndpoint>
        else
            let mutable endpoint = EmbeddingEndpoint.Default
            let fields =
                dict
                    [ "baseUrl", fun v -> endpoint <- { endpoint with BaseUrl = ConfigurationJson.readString "embeddings.baseUrl" v }
                      "apiKey", fun v -> endpoint <- { endpoint with ApiKey = ConfigurationJson.readOptionalString "embeddings.apiKey" v }
                      "apiKeyEnvironmentVariable", fun v -> endpoint <- { endpoint with ApiKeyEnvironmentVariable = ConfigurationJson.readOptionalString "embeddings.apiKeyEnvironmentVariable" v }
                      "model", fun v -> endpoint <- { endpoint with Model = ConfigurationJson.readString "embeddings.model" v }
                      "dimensions", fun v -> endpoint <- { endpoint with Dimensions = ConfigurationJson.readInt32 "embeddings.dimensions" v }
                      "maxContextTokens", fun v -> endpoint <- { endpoint with MaxContextTokens = ConfigurationJson.readInt32 "embeddings.maxContextTokens" v }
                      "batchSize", fun v -> endpoint <- { endpoint with BatchSize = ConfigurationJson.readInt32 "embeddings.batchSize" v }
                      "timeout", fun v -> endpoint <- { endpoint with Timeout = ConfigurationJson.readTimeSpan "embeddings.timeout" v }
                      "tokenizerPath", fun v -> endpoint <- { endpoint with TokenizerPath = ConfigurationJson.readOptionalString "embeddings.tokenizerPath" v } ]
                |> fun d -> d.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)
            ConfigurationJson.applyObject "embeddings" element fields
            endpoint

    let private applyLimits (element: JsonElement) =
        if element.ValueKind = JsonValueKind.Null then ZipBombLimits.Default
        else
            let mutable limits = ZipBombLimits.Default
            let fields =
                dict
                    [ "maxCompressedBytes", fun v -> limits <- { limits with MaxCompressedBytes = ConfigurationJson.readInt64 "limits.maxCompressedBytes" v }
                      "maxUncompressedBytes", fun v -> limits <- { limits with MaxUncompressedBytes = ConfigurationJson.readInt64 "limits.maxUncompressedBytes" v }
                      "maxExpansionRatio", fun v -> limits <- { limits with MaxExpansionRatio = ConfigurationJson.readDouble "limits.maxExpansionRatio" v }
                      "maxNestingDepth", fun v -> limits <- { limits with MaxNestingDepth = ConfigurationJson.readInt32 "limits.maxNestingDepth" v }
                      "maxEntryCount", fun v -> limits <- { limits with MaxEntryCount = ConfigurationJson.readInt32 "limits.maxEntryCount" v } ]
                |> fun d -> d.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)
            ConfigurationJson.applyObject "limits" element fields
            limits

    let private applyStorage (element: JsonElement) =
        if element.ValueKind = JsonValueKind.Null then StorageSettings.Default
        else
            let mutable storage = StorageSettings.Default
            let fields =
                dict
                    [ "directory", fun v -> storage <- { storage with Directory = ConfigurationJson.readString "storage.directory" v }
                      "maxDiskBytes", fun v -> storage <- { storage with MaxDiskBytes = ConfigurationJson.readInt64 "storage.maxDiskBytes" v }
                      "retainAfterSuccess", fun v -> storage <- { storage with RetainAfterSuccess = ConfigurationJson.readBoolean "storage.retainAfterSuccess" v }
                      "retentionPeriod", fun v -> storage <- { storage with RetentionPeriod = ConfigurationJson.readTimeSpan "storage.retentionPeriod" v } ]
                |> fun d -> d.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)
            ConfigurationJson.applyObject "storage" element fields
            storage

    let private applyResilience (element: JsonElement) =
        if element.ValueKind = JsonValueKind.Null then ResilienceSettings.Default
        else
            let mutable resilience = ResilienceSettings.Default
            let fields =
                dict
                    [ "retryLimit", fun v -> resilience <- { resilience with RetryLimit = ConfigurationJson.readInt32 "resilience.retryLimit" v }
                      "initialRetryDelay", fun v -> resilience <- { resilience with InitialRetryDelay = ConfigurationJson.readTimeSpan "resilience.initialRetryDelay" v }
                      "maxRetryDelay", fun v -> resilience <- { resilience with MaxRetryDelay = ConfigurationJson.readTimeSpan "resilience.maxRetryDelay" v }
                      "circuitFailureThreshold", fun v -> resilience <- { resilience with CircuitFailureThreshold = ConfigurationJson.readInt32 "resilience.circuitFailureThreshold" v }
                      "circuitOpenDuration", fun v -> resilience <- { resilience with CircuitOpenDuration = ConfigurationJson.readTimeSpan "resilience.circuitOpenDuration" v }
                      "recoveryAttempts", fun v -> resilience <- { resilience with RecoveryAttempts = ConfigurationJson.readInt32 "resilience.recoveryAttempts" v }
                      "extractionDeadline", fun v -> resilience <- { resilience with ExtractionDeadline = ConfigurationJson.readNullableTimeSpan "resilience.extractionDeadline" v } ]
                |> fun d -> d.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)
            ConfigurationJson.applyObject "resilience" element fields
            resilience

    let private applyMask (path: string) (element: JsonElement) =
        require (element.ValueKind = JsonValueKind.Object) ("Configuration property '" + path + "' must be an object.")
        let mutable mask =
            { Name = ""
              Red = 0uy
              Green = 0uy
              Blue = 0uy
              Tolerance = 0 }
        let fields =
            dict
                [ "name", fun v -> mask <- { mask with Name = ConfigurationJson.readString (path + ".name") v }
                  "red", fun v -> mask <- { mask with Red = ConfigurationJson.readByte (path + ".red") v }
                  "green", fun v -> mask <- { mask with Green = ConfigurationJson.readByte (path + ".green") v }
                  "blue", fun v -> mask <- { mask with Blue = ConfigurationJson.readByte (path + ".blue") v }
                  "tolerance", fun v -> mask <- { mask with Tolerance = ConfigurationJson.readInt32 (path + ".tolerance") v } ]
            |> fun d -> d.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)
        ConfigurationJson.applyObject path element fields
        mask

    let private applyMasks (element: JsonElement) =
        if element.ValueKind <> JsonValueKind.Array then
            ConfigurationJson.expect "inkColors" "array" element
        let masks = ResizeArray<InkColorMask>()
        let mutable index = 0
        for item in element.EnumerateArray() do
            masks.Add(applyMask ("inkColors[" + string index + "]") item)
            index <- index + 1
        masks.ToArray()

    let bind (root: JsonElement) =
        require (root.ValueKind = JsonValueKind.Object) "Configuration root must be a JSON object."
        let mutable configuration = HelixConfiguration.Default
        let fields =
            dict
                [ "primaryVision", fun v -> configuration <- { configuration with PrimaryVision = applyVision "primaryVision" v }
                  "secondaryVision", fun v -> configuration <- { configuration with SecondaryVision = applyVision "secondaryVision" v }
                  "limits", fun v -> configuration <- { configuration with Limits = applyLimits v }
                  "rasterizationDpi", fun v -> configuration <- { configuration with RasterizationDpi = ConfigurationJson.readInt32 "rasterizationDpi" v }
                  "maxPagePixels", fun v -> configuration <- { configuration with MaxPagePixels = ConfigurationJson.readInt32 "maxPagePixels" v }
                  "programmaticOcrEnabled", fun v -> configuration <- { configuration with ProgrammaticOcrEnabled = ConfigurationJson.readBoolean "programmaticOcrEnabled" v }
                  "tesseractEnabled", fun v -> configuration <- { configuration with TesseractEnabled = ConfigurationJson.readBoolean "tesseractEnabled" v }
                  "tessDataPath", fun v -> configuration <- { configuration with TessDataPath = ConfigurationJson.readOptionalString "tessDataPath" v }
                  "tesseractLanguage", fun v -> configuration <- { configuration with TesseractLanguage = ConfigurationJson.readString "tesseractLanguage" v }
                  "interpretFigures", fun v -> configuration <- { configuration with InterpretFigures = ConfigurationJson.readBoolean "interpretFigures" v }
                  "containsHandwriting", fun v -> configuration <- { configuration with ContainsHandwriting = ConfigurationJson.readBoolean "containsHandwriting" v }
                  "containsSpecializedNotation", fun v -> configuration <- { configuration with ContainsSpecializedNotation = ConfigurationJson.readBoolean "containsSpecializedNotation" v }
                  "maxDegreeOfParallelism", fun v -> configuration <- { configuration with MaxDegreeOfParallelism = ConfigurationJson.readInt32 "maxDegreeOfParallelism" v }
                  "customSystemPrompt", fun v -> configuration <- { configuration with CustomSystemPrompt = ConfigurationJson.readOptionalString "customSystemPrompt" v }
                  "secondaryDisagreementThreshold", fun v -> configuration <- { configuration with SecondaryDisagreementThreshold = ConfigurationJson.readDouble "secondaryDisagreementThreshold" v }
                  "minimumNativeTextLength", fun v -> configuration <- { configuration with MinimumNativeTextLength = ConfigurationJson.readInt32 "minimumNativeTextLength" v }
                  "imageProfile", fun v -> configuration <- { configuration with ImageProfile = ConfigurationJson.readEnum "imageProfile" imageProfiles v }
                  "languages", fun v -> configuration <- { configuration with Languages = ConfigurationJson.readStringArray "languages" v }
                  "additionalVocabulary", fun v -> configuration <- { configuration with AdditionalVocabulary = ConfigurationJson.readStringArray "additionalVocabulary" v }
                  "inkColors", fun v -> configuration <- { configuration with InkColors = applyMasks v }
                  "detectHandwriting", fun v -> configuration <- { configuration with DetectHandwriting = ConfigurationJson.readBoolean "detectHandwriting" v }
                  "includeFigureImages", fun v -> configuration <- { configuration with IncludeFigureImages = ConfigurationJson.readNullableBoolean "includeFigureImages" v }
                  "maxMemoryBytes", fun v -> configuration <- { configuration with MaxMemoryBytes = ConfigurationJson.readInt64 "maxMemoryBytes" v }
                  "maxPages", fun v -> configuration <- { configuration with MaxPages = ConfigurationJson.readInt32 "maxPages" v }
                  "embeddings", fun v -> configuration <- { configuration with Embeddings = applyEmbedding v }
                  "generateLexemes", fun v -> configuration <- { configuration with GenerateLexemes = ConfigurationJson.readBoolean "generateLexemes" v }
                  "generateTrigrams", fun v -> configuration <- { configuration with GenerateTrigrams = ConfigurationJson.readBoolean "generateTrigrams" v }
                  "storage", fun v -> configuration <- { configuration with Storage = applyStorage v }
                  "resilience", fun v -> configuration <- { configuration with Resilience = applyResilience v } ]
            |> fun d -> d.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)
        ConfigurationJson.applyObject "" root fields
        configuration

    let fromBytes (bytes: byte[]) (resolveFileKeys: bool) =
        use document = ConfigurationJson.parse bytes
        let configuration = bind document.RootElement
        let configuration =
            if not resolveFileKeys then configuration
            else
                { configuration with
                    PrimaryVision = resolveVisionFile "Primary vision" configuration.PrimaryVision
                    SecondaryVision = resolveVisionFile "Secondary vision" configuration.SecondaryVision
                    Embeddings = resolveEmbeddingFile configuration.Embeddings }
        validate configuration
