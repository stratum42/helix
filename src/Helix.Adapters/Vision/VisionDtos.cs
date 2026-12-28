using System.Text.Json;
using System.Text.Json.Serialization;

namespace Helix.Adapters.Vision;

internal sealed class VisionDocumentDto
{
    public string? Contract { get; set; }
    public string? ModelVersion { get; set; }
    public string? Interpretation { get; set; }
    public List<VisionBlockDto>? Blocks { get; set; }
}

internal sealed class VisionBlockDto
{
    public string? Id { get; set; }
    public string? Type { get; set; }
    public string? Text { get; set; }
    public double? Confidence { get; set; }
    public double[]? Box { get; set; }
    public string? Handwriting { get; set; }
    public string? Language { get; set; }
    public int? Level { get; set; }
    public List<VisionLineDto>? Lines { get; set; }
    public List<VisionCellDto>? Cells { get; set; }
    public VisionChartDto? Chart { get; set; }
    public VisionDiagramDto? Diagram { get; set; }
    public VisionFormDto? Form { get; set; }
    public VisionImageDto? Image { get; set; }
    public List<VisionBlockDto>? Children { get; set; }
}

internal sealed class VisionLineDto
{
    public string? Text { get; set; }
    public double? Confidence { get; set; }
    public double[]? Box { get; set; }
    public List<VisionSpanDto>? Spans { get; set; }
}

internal sealed class VisionSpanDto
{
    public string? Text { get; set; }
    public double? Confidence { get; set; }
    public double[]? Box { get; set; }
    public bool? Bold { get; set; }
    public bool? Italic { get; set; }
    public bool? Underline { get; set; }
    public bool? Formula { get; set; }
}

internal sealed class VisionCellDto
{
    public int? Row { get; set; }
    public int? Column { get; set; }
    public int? RowSpan { get; set; }
    public int? ColumnSpan { get; set; }
    public bool? IsHeader { get; set; }
    public string? Text { get; set; }
    public double? Confidence { get; set; }
    public double[]? Box { get; set; }
    public List<VisionBlockDto>? Content { get; set; }
}

internal sealed class VisionChartDto
{
    public string? ChartType { get; set; }
    public string? Title { get; set; }
    public VisionAxisDto? XAxis { get; set; }
    public VisionAxisDto? YAxis { get; set; }
    public List<string>? Legend { get; set; }
    public List<VisionSeriesDto>? Series { get; set; }
}

internal sealed class VisionAxisDto
{
    public string? Title { get; set; }
    public string? Unit { get; set; }
    public double? Minimum { get; set; }
    public double? Maximum { get; set; }
}

internal sealed class VisionSeriesDto
{
    public string? Name { get; set; }
    public List<VisionPointDto>? Points { get; set; }
}

internal sealed class VisionPointDto
{
    public string? Category { get; set; }
    public double? X { get; set; }
    public double? Y { get; set; }
    public string? Label { get; set; }
    public string? ValueKind { get; set; }
    public double? Confidence { get; set; }
    public double[]? Box { get; set; }
}

internal sealed class VisionDiagramDto
{
    public List<VisionNodeDto>? Nodes { get; set; }
    public List<VisionEdgeDto>? Edges { get; set; }
}

internal sealed class VisionNodeDto
{
    public string? Id { get; set; }
    public string? Label { get; set; }
    public double? Confidence { get; set; }
    public double[]? Box { get; set; }
}

internal sealed class VisionEdgeDto
{
    public string? From { get; set; }
    public string? To { get; set; }
    public string? Label { get; set; }
    public bool? Directed { get; set; }
    public double? Confidence { get; set; }
}

internal sealed class VisionFormDto
{
    public string? Name { get; set; }
    public List<VisionFieldDto>? Fields { get; set; }
}

internal sealed class VisionFieldDto
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? Label { get; set; }
    public string? FieldType { get; set; }
    public string? Value { get; set; }
    public List<string>? Options { get; set; }
    public bool? Selected { get; set; }
    public bool? IsEmpty { get; set; }
    public double? Confidence { get; set; }
    public double[]? Box { get; set; }
    public double[]? LabelBox { get; set; }
}

internal sealed class VisionImageDto
{
    public string? AlternativeText { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    AllowTrailingCommas = false,
    ReadCommentHandling = JsonCommentHandling.Disallow)]
[JsonSerializable(typeof(VisionDocumentDto))]
internal partial class VisionJsonContext : JsonSerializerContext;
