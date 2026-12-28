namespace Helix

open System

/// Axis-aligned box. Origin is the top-left of the page.
[<CLIMutable>]
type BoundingBox =
    { X: float
      Y: float
      Width: float
      Height: float }

    member this.Right = this.X + this.Width
    member this.Bottom = this.Y + this.Height
    member this.Area = max 0.0 this.Width * max 0.0 this.Height

    static member Empty = { X = 0.0; Y = 0.0; Width = 0.0; Height = 0.0 }

    static member FromEdges(left: float, top: float, right: float, bottom: float) =
        { X = left; Y = top; Width = max 0.0 (right - left); Height = max 0.0 (bottom - top) }

    member this.Intersection(other: BoundingBox) =
        let l = max this.X other.X
        let t = max this.Y other.Y
        let r = min this.Right other.Right
        let b = min this.Bottom other.Bottom
        BoundingBox.FromEdges(l, t, max l r, max t b)

    member this.Union(other: BoundingBox) =
        BoundingBox.FromEdges(min this.X other.X, min this.Y other.Y, max this.Right other.Right, max this.Bottom other.Bottom)

/// One contributing extraction source and the processing applied to it.
[<CLIMutable>]
type SourceContribution =
    { Source: string
      Preprocessing: string[]
      ModelVersion: string }

/// Records which sources, preprocessing steps, and model version contributed to a span.
[<CLIMutable>]
type Provenance =
    { Sources: string[]
      Preprocessing: string[]
      ModelVersion: string
      Contributions: SourceContribution[]
      Language: string
      Notes: string[] }

type ElementType =
    | Paragraph = 0
    | Heading = 1
    | OrderedList = 2
    | UnorderedList = 3
    | ListItem = 4
    | Header = 5
    | Footer = 6
    | Caption = 7
    | Annotation = 8
    | Table = 9
    | Picture = 10
    | Chart = 11
    | Diagram = 12
    | Form = 13
    | FormField = 14
    | Formula = 15
    | Message = 16

[<CLIMutable>]
type TextFormatting =
    { Bold: bool
      Italic: bool
      Underline: bool
      FontName: string
      FontSize: float }

[<CLIMutable>]
type TextSpan =
    { Text: string
      Bounds: BoundingBox
      Confidence: float
      Provenance: Provenance
      Formatting: TextFormatting }

[<CLIMutable>]
type TextLine =
    { Text: string
      Bounds: BoundingBox
      Confidence: float
      Spans: TextSpan[] }

[<CLIMutable>]
type TextContent =
    { Level: int
      IndentLevel: int
      Language: string
      IsHandwritten: bool
      Lines: TextLine[] }

type MessageRole =
    | Chat = 0
    | Email = 1
    | Quoted = 2
    | Forwarded = 3

/// One party-separated turn in a chat or email thread.
[<CLIMutable>]
type MessageContent =
    { Party: string
      Timestamp: string
      Subject: string
      Role: MessageRole
      Body: string }

/// A mathematical expression kept as one span or one displayed block.
[<CLIMutable>]
type FormulaContent =
    { Text: string
      Linear: string
      Bounds: BoundingBox
      Displayed: bool }

/// Encoded image data. The array is owned by the result and must be treated as read-only.
[<CLIMutable>]
type ImageContent =
    { Data: byte[]
      MediaType: string
      Width: int
      Height: int
      AlternativeText: string }

type ChartValueKind =
    | Exact = 0
    | Estimated = 1
    | Unknown = 2

[<CLIMutable>]
type ChartAxis =
    { Title: string
      Unit: string
      Minimum: Nullable<float>
      Maximum: Nullable<float> }

[<CLIMutable>]
type ChartPoint =
    { Category: string
      X: Nullable<float>
      Y: Nullable<float>
      Label: string
      ValueKind: ChartValueKind
      Confidence: float
      Bounds: BoundingBox
      Provenance: Provenance }

[<CLIMutable>]
type ChartSeries =
    { Name: string
      Points: ChartPoint[] }

[<CLIMutable>]
type ChartInfo =
    { ChartType: string
      Title: string
      XAxis: ChartAxis
      YAxis: ChartAxis
      Legend: string[]
      Series: ChartSeries[] }

[<CLIMutable>]
type DiagramNode =
    { Id: string
      Label: string
      Bounds: BoundingBox
      Confidence: float
      Provenance: Provenance }

[<CLIMutable>]
type DiagramEdge =
    { From: string
      To: string
      Label: string
      Directed: bool
      Confidence: float
      Provenance: Provenance }

[<CLIMutable>]
type DiagramContent =
    { Nodes: DiagramNode[]
      Edges: DiagramEdge[] }

type FormFieldType =
    | Text = 0
    | Checkbox = 1
    | Radio = 2
    | Choice = 3
    | Signature = 4
    | Button = 5

[<CLIMutable>]
type FormField =
    { Id: string
      Name: string
      Label: string
      FieldType: FormFieldType
      Value: string
      Options: string[]
      Selected: Nullable<bool>
      IsEmpty: bool
      Bounds: BoundingBox
      LabelBounds: BoundingBox
      Confidence: float
      Provenance: Provenance }

[<CLIMutable>]
type FormContent =
    { Name: string
      Fields: FormField[] }

/// A reconciled element. Kind is text, table, or figure; Type gives the specific structure.
[<CLIMutable>]
type Block =
    { Id: string
      ParentId: string
      Kind: string
      Type: ElementType
      Text: string
      Bounds: BoundingBox
      Confidence: float
      Provenance: Provenance
      ReadingOrder: int
      Cells: TableCell[]
      Interpretation: string
      Chart: ChartInfo
      TextContent: TextContent
      Image: ImageContent
      Diagram: DiagramContent
      Form: FormContent
      Formula: FormulaContent
      Message: MessageContent
      Children: Block[] }

and [<CLIMutable>] TableCell =
    { Row: int
      Column: int
      RowSpan: int
      ColumnSpan: int
      IsHeader: bool
      Text: string
      Confidence: float
      Bounds: BoundingBox
      Provenance: Provenance
      Content: Block[] }

/// One extracted page. Blocks are in reading order.
[<CLIMutable>]
type Page =
    { Number: int
      Width: float
      Height: float
      Blocks: Block[] }

type RelationshipType =
    | CaptionOf = 0
    | ContinuesTable = 1
    | Describes = 2

[<CLIMutable>]
type ElementRelationship =
    { Type: RelationshipType
      From: string
      To: string }

type LexemeKind =
    | Word = 0
    | Number = 1
    | Date = 2
    | Email = 3
    | Url = 4
    | Identifier = 5
    | Formula = 6

/// A structural unit and its text embedding. Offsets are UTF-16 positions within the source element's text.
[<CLIMutable>]
type EmbeddingUnit =
    { Id: string
      ElementId: string
      ParentId: string
      PageNumber: int
      ReadingOrder: int
      Kind: ElementType
      PartIndex: int
      PartCount: int
      Language: string
      Start: int
      Length: int
      Text: string
      TokenEstimate: int
      Vector: float32[]
      Dimensions: int
      Model: string }

[<CLIMutable>]
type Lexeme =
    { ElementId: string
      PageNumber: int
      ReadingOrder: int
      Kind: LexemeKind
      Surface: string
      Normalized: string
      Language: string
      Start: int
      Length: int
      InDictionary: bool
      Components: string[] }

[<CLIMutable>]
type Trigram =
    { ElementId: string
      PageNumber: int
      ReadingOrder: int
      Value: string
      Start: int }

type InferenceKind =
    | Vision = 0
    | Embedding = 1

type CircuitState =
    | Closed = 0
    | Open = 1
    | HalfOpen = 2

/// One attempt to call a remote inference endpoint. Contains no document content or credentials.
[<CLIMutable>]
type InferenceTelemetry =
    { Sequence: int64
      Kind: InferenceKind
      Endpoint: string
      Model: string
      RequestId: string
      Attempt: int
      StatusCode: int
      Succeeded: bool
      DurationMilliseconds: float
      QueueMilliseconds: float
      RequestBytes: int64
      ResponseBytes: int64
      InputCount: int
      InputTokens: int64
      OutputTokens: int64
      Dimensions: int
      WillRetry: bool
      Circuit: CircuitState
      Error: string }

[<CLIMutable>]
type RecoveryEvent =
    { Stage: string
      PageNumber: int
      Attempt: int
      Action: string
      Reason: string }

[<CLIMutable>]
type HelixDocument =
    { Format: string
      Pages: Page[]
      Relationships: ElementRelationship[]
      Embeddings: EmbeddingUnit[]
      Lexemes: Lexeme[]
      Trigrams: Trigram[]
      Inference: InferenceTelemetry[]
      Recovery: RecoveryEvent[]
      CallbackFailures: int }

type HelixErrorKind =
    | ZipBombRejection = 0
    | ContentDisarmRejection = 1
    | UnsupportedFormat = 2
    | VisionEndpointFailure = 3
    | InternalFailure = 4
    | InvalidConfiguration = 5
    | Canceled = 6
    | EmbeddingEndpointFailure = 7
    | StorageFailure = 8
    | DeadlineExceeded = 9
    | CircuitOpen = 10

/// Typed failure raised by Helix. The message never contains document text or credentials.
type HelixException(kind: HelixErrorKind, message: string, inner: Exception) =
    inherit Exception(message, inner)
    new(kind: HelixErrorKind, message: string) = HelixException(kind, message, null)
    member _.Kind = kind

/// One typed extraction failure. Checkpoint and RecoveryId are set only when a store was retained.
[<CLIMutable>]
type HelixError =
    { Kind: HelixErrorKind
      Message: string
      Checkpoint: byte[]
      RecoveryId: string }

/// Result of ExtractAsync, ExtractResumableAsync, or ResumeAsync. Succeeded is true only when Error is null and Document is present.
[<CLIMutable>]
type HelixResult =
    { Document: HelixDocument
      Error: HelixError }

    member this.Succeeded = isNull (box this.Error) && not (isNull (box this.Document))

/// Factories for constructing elements with empty optional content.
module Elements =
    let source (name: string) : Provenance =
        { Sources = [| name |]
          Preprocessing = [||]
          ModelVersion = ""
          Contributions = [| { Source = name; Preprocessing = [||]; ModelVersion = "" } |]
          Language = ""
          Notes = [||] }

    let category (kind: ElementType) =
        match kind with
        | ElementType.Table -> "table"
        | ElementType.Picture
        | ElementType.Chart
        | ElementType.Diagram -> "figure"
        | ElementType.Paragraph
        | ElementType.Heading
        | ElementType.OrderedList
        | ElementType.UnorderedList
        | ElementType.ListItem
        | ElementType.Header
        | ElementType.Footer
        | ElementType.Caption
        | ElementType.Annotation
        | ElementType.Form
        | ElementType.FormField
        | ElementType.Formula
        | ElementType.Message -> "text"
        | other -> invalidArg "kind" (sprintf "Unknown element type %A" other)

    let create (kind: ElementType) (text: string) (bounds: BoundingBox) (confidence: float) (provenance: Provenance) : Block =
        { Id = ""
          ParentId = ""
          Kind = category kind
          Type = kind
          Text = text
          Bounds = bounds
          Confidence = confidence
          Provenance = provenance
          ReadingOrder = 0
          Cells = [||]
          Interpretation = ""
          Chart = Unchecked.defaultof<ChartInfo>
          TextContent = Unchecked.defaultof<TextContent>
          Image = Unchecked.defaultof<ImageContent>
          Diagram = Unchecked.defaultof<DiagramContent>
          Form = Unchecked.defaultof<FormContent>
          Formula = Unchecked.defaultof<FormulaContent>
          Message = Unchecked.defaultof<MessageContent>
          Children = [||] }
