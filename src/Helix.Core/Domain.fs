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
      Language: string
      IsHandwritten: bool
      Lines: TextLine[] }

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

[<CLIMutable>]
type HelixDocument =
    { Format: string
      Pages: Page[]
      Relationships: ElementRelationship[] }

type HelixErrorKind =
    | ZipBombRejection = 0
    | ContentDisarmRejection = 1
    | UnsupportedFormat = 2
    | VisionEndpointFailure = 3
    | InternalFailure = 4
    | InvalidConfiguration = 5
    | Canceled = 6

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
        | ElementType.FormField -> "text"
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
          Children = [||] }
