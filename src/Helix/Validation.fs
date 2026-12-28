namespace Helix.Processing

open System
open System.Collections.Frozen
open Helix
open Helix.Adapters.Contracts

module Validation =
    let languages =
        [| "bg"; "hr"; "cs"; "da"; "nl"; "en"; "et"; "fi"; "fr"; "de"; "el"; "hu"
           "ga"; "it"; "lv"; "lt"; "mt"; "pl"; "pt"; "ro"; "sk"; "sl"; "es"; "sv" |]

    let private supported = languages.ToFrozenDictionary((fun x -> x), StringComparer.OrdinalIgnoreCase)

    let private allowedDimensions =
        set [ 256; 512; 768; 1024; 1536; 2048 ]

    let private invalid message =
        raise (HelixException(HelixErrorKind.InvalidConfiguration, message))

    let private require condition message =
        if not condition then invalid message

    let normalizeLanguage (language: string) =
        if String.IsNullOrWhiteSpace language then invalid "Language codes cannot be empty."
        let parts = language.Trim().Replace('_', '-').Split('-')
        let primary = parts[0].ToLowerInvariant()
        if not (supported.ContainsKey primary) then
            invalid ("Unsupported language: " + language)
        primary

    let private positive (name: string) (value: Nullable<int>) =
        require (not value.HasValue || value.Value > 0) (name + " must be positive.")

    let private requireHttpUrl (name: string) (url: string) =
        let mutable uri = Unchecked.defaultof<Uri>
        require
            (not (String.IsNullOrWhiteSpace url)
             && Uri.TryCreate(url, UriKind.Absolute, &uri)
             && (uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps))
            (name + " base URL must be an absolute HTTP or HTTPS URL.")
        require (String.IsNullOrWhiteSpace uri.UserInfo) (name + " base URL must not contain credentials.")

    let private resolveKey (name: string) (apiKey: string) (variable: string) =
        let hasKey = not (String.IsNullOrWhiteSpace apiKey)
        let hasVariable = not (String.IsNullOrWhiteSpace variable)
        let resolvers =
            dict
                [ (true, false), fun () -> apiKey
                  (true, true), fun () -> apiKey
                  (false, false), fun () -> ""
                  (false, true),
                  fun () ->
                      let value = Environment.GetEnvironmentVariable variable
                      require (not (String.IsNullOrWhiteSpace value)) (name + " API key environment variable '" + variable + "' is not set.")
                      value ]
        resolvers[(hasKey, hasVariable)]()

    let private endpoint (name: string) (value: VisionEndpoint) =
        if Geometry.isNull value then value
        else
            requireHttpUrl name value.BaseUrl
            require (not (String.IsNullOrWhiteSpace value.Model)) (name + " model is required.")
            require (value.Timeout > TimeSpan.Zero) (name + " timeout must be positive.")
            require (value.RetryLimit >= 0 && value.RetryLimit <= 10) (name + " retry limit must be between 0 and 10.")
            let image = if Geometry.isNull value.Image then VisionImageSettings.Default else value.Image
            positive (name + " maximum image width") image.MaxWidth
            positive (name + " maximum image height") image.MaxHeight
            positive (name + " maximum image pixels") image.MaxPixels
            positive (name + " maximum encoded image bytes") image.MaxEncodedBytes
            positive (name + " image long edge") image.LongEdge
            let format = if isNull image.Format then "" else image.Format.Trim().ToLowerInvariant()
            require (format = "png" || format = "jpeg" || format = "jpg" || format = "webp") (name + " image format must be png, jpeg, or webp.")
            require (image.Quality >= 1 && image.Quality <= 100) (name + " image quality must be between 1 and 100.")
            require (image.QualityFloor >= 1 && image.QualityFloor <= image.Quality) (name + " image quality floor must be between 1 and the configured quality.")
            { value with
                ApiKey = resolveKey name value.ApiKey value.ApiKeyEnvironmentVariable
                Image = { image with Format = format } }

    let private validateEmbeddingShape (value: EmbeddingEndpoint) =
        require (allowedDimensions.Contains value.Dimensions) "Embedding dimensions must be 256, 512, 768, 1024, 1536, or 2048."
        require (value.MaxContextTokens >= 1 && value.MaxContextTokens <= 128000) "Embedding context limit must be between 1 and 128000."
        require (value.BatchSize >= 1 && value.BatchSize <= 256) "Embedding batch size must be between 1 and 256."
        require (value.Timeout > TimeSpan.Zero) "Embedding timeout must be positive."
        if not (String.IsNullOrWhiteSpace value.TokenizerPath) then
            require (IO.File.Exists value.TokenizerPath) "Tokenizer file was not found."
            let length = IO.FileInfo(value.TokenizerPath).Length
            require (length > 0L && length <= int64 Helix.Adapters.Language.TokenizerFile.MaxBytes) "Tokenizer file must be between 1 byte and 32 MiB."

    let private embeddings (value: EmbeddingEndpoint) =
        if Geometry.isNull value then value
        else
            validateEmbeddingShape value
            let configured = not (String.IsNullOrWhiteSpace value.BaseUrl)
            let handlers =
                dict
                    [ false, fun () -> value
                      true,
                      fun () ->
                          requireHttpUrl "Embedding" value.BaseUrl
                          require (not (String.IsNullOrWhiteSpace value.Model)) "Embedding model is required."
                          { value with ApiKey = resolveKey "Embedding" value.ApiKey value.ApiKeyEnvironmentVariable } ]
            handlers[configured]()

    let private storage (value: StorageSettings) =
        let value = if Geometry.isNull value then StorageSettings.Default else value
        require (not (String.IsNullOrWhiteSpace value.Directory)) "Storage directory is required."
        require (value.MaxDiskBytes > 0L) "Storage disk quota must be positive."
        require (value.RetentionPeriod >= TimeSpan.Zero) "Storage retention period cannot be negative."
        value

    let private resilience (value: ResilienceSettings) =
        let value = if Geometry.isNull value then ResilienceSettings.Default else value
        require (value.RetryLimit >= 0 && value.RetryLimit <= 10) "Retry limit must be between 0 and 10."
        require (value.InitialRetryDelay > TimeSpan.Zero) "Initial retry delay must be positive."
        require (value.MaxRetryDelay >= value.InitialRetryDelay) "Maximum retry delay must be at least the initial retry delay."
        require (value.CircuitFailureThreshold >= 1 && value.CircuitFailureThreshold <= 100) "Circuit failure threshold must be between 1 and 100."
        require (value.CircuitOpenDuration > TimeSpan.Zero) "Circuit open duration must be positive."
        require (value.RecoveryAttempts >= 0 && value.RecoveryAttempts <= 10) "Recovery attempts must be between 0 and 10."
        require
            (not value.ExtractionDeadline.HasValue || value.ExtractionDeadline.Value > TimeSpan.Zero)
            "Extraction deadline must be positive when set."
        value

    let private copy (values: 'T[]) = if isNull values then [||] else Array.copy values

    /// Validates and snapshots caller configuration for one invocation.
    let snapshot (input: HelixConfiguration) : HelixConfiguration =
        let c = if Geometry.isNull input then HelixConfiguration.Default else input
        require (not (Geometry.isNull c.Limits)) "Security limits are required."
        let l = c.Limits
        require (l.MaxCompressedBytes > 0L && l.MaxUncompressedBytes > 0L) "Size limits must be positive."
        require (Double.IsFinite l.MaxExpansionRatio && l.MaxExpansionRatio >= 1.0) "Expansion ratio must be finite and at least 1."
        require (l.MaxNestingDepth >= 0 && l.MaxNestingDepth <= 32) "Nesting depth must be between 0 and 32."
        require (l.MaxEntryCount > 0) "Entry count limit must be positive."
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
        if not (String.IsNullOrWhiteSpace c.TessDataPath) then
            require (System.IO.Directory.Exists c.TessDataPath) "Tesseract tessdata directory is missing."
        let masks = copy c.InkColors
        for mask in masks do
            require (not (Geometry.isNull mask)) "Ink color masks cannot contain null."
            require (mask.Tolerance >= 0 && mask.Tolerance <= 255) "Ink color tolerance must be between 0 and 255."
        { c with
            PrimaryVision = endpoint "Primary vision" c.PrimaryVision
            SecondaryVision = endpoint "Secondary vision" c.SecondaryVision
            Languages = copy c.Languages |> Array.map normalizeLanguage |> Array.distinct
            AdditionalVocabulary = copy c.AdditionalVocabulary
            InkColors = masks
            Embeddings = embeddings c.Embeddings
            Storage = storage c.Storage
            Resilience = resilience c.Resilience
            Limits =
                { MaxCompressedBytes = l.MaxCompressedBytes
                  MaxUncompressedBytes = l.MaxUncompressedBytes
                  MaxExpansionRatio = l.MaxExpansionRatio
                  MaxNestingDepth = l.MaxNestingDepth
                  MaxEntryCount = l.MaxEntryCount } }
