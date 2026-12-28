namespace Helix

open System

/// Axis-aligned box in page coordinates. Origin is the top-left of the page.
[<CLIMutable>]
type BoundingBox =
    { X: float
      Y: float
      Width: float
      Height: float }

/// Records which sources, preprocessing steps, and model version contributed to a span.
[<CLIMutable>]
type Provenance =
    { Sources: string[]
      Preprocessing: string[]
      ModelVersion: string }

[<CLIMutable>]
type TableCell =
    { Row: int
      Column: int
      RowSpan: int
      ColumnSpan: int
      Text: string
      Confidence: float
      Bounds: BoundingBox
      Provenance: Provenance }

[<CLIMutable>]
type ChartInfo =
    { ChartType: string
      Series: string[] }

/// One reconciled block. Kind is text, table, or figure.
[<CLIMutable>]
type Block =
    { Kind: string
      Text: string
      Bounds: BoundingBox
      Confidence: float
      Provenance: Provenance
      ReadingOrder: int
      Cells: TableCell[]
      Interpretation: string
      Chart: ChartInfo }

[<CLIMutable>]
type Page =
    { Number: int
      Width: float
      Height: float
      Blocks: Block[] }

[<CLIMutable>]
type HelixDocument =
    { Format: string
      Pages: Page[] }

type HelixErrorKind =
    | ZipBombRejection = 0
    | ContentDisarmRejection = 1
    | UnsupportedFormat = 2
    | VisionEndpointFailure = 3
    | InternalFailure = 4

[<CLIMutable>]
type HelixError =
    { Kind: HelixErrorKind
      Message: string
      Checkpoint: byte[] }

[<CLIMutable>]
type HelixResult =
    { Document: HelixDocument
      Error: HelixError }

    member this.Succeeded = isNull (box this.Error) && not (isNull (box this.Document))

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
      MinimumNativeTextLength: int }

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
          MinimumNativeTextLength = 20 }
