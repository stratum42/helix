namespace Helix

open System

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
      Model: string
      Image: VisionImageSettings
      Timeout: TimeSpan
      RetryLimit: int }

[<CLIMutable>]
type PageImage =
    { PageNumber: int
      Bytes: byte[]
      MediaType: string }

[<CLIMutable>]
type EmbeddingEndpoint =
    { BaseUrl: string
      ApiKey: string
      Model: string
      Dimensions: int
      MaxUnitTokens: int
      BatchSize: int
      Timeout: TimeSpan }

    static member Default =
        { BaseUrl = ""
          ApiKey = ""
          Model = ""
          Dimensions = 2048
          MaxUnitTokens = 512
          BatchSize = 16
          Timeout = TimeSpan.FromSeconds(60.0) }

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

    static member Default =
        { PrimaryVision = Unchecked.defaultof<VisionEndpoint>
          SecondaryVision = Unchecked.defaultof<VisionEndpoint>
          Limits = ZipBombLimits.Default
          RasterizationDpi = 200
          MaxPagePixels = 20_000_000
          ProgrammaticOcrEnabled = true
          TesseractEnabled = false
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
