using System.Collections.Frozen;
using Helix;
using Helix.Adapters.Contracts;

namespace Helix.Adapters.Vision;

internal static class VisionMapper
{
    private const int MaxDepth = 8;
    private const int MaxBlocks = 4000;

    private static readonly FrozenDictionary<string, ElementType> Types = new Dictionary<string, ElementType>(StringComparer.Ordinal)
    {
        ["paragraph"] = ElementType.Paragraph,
        ["heading"] = ElementType.Heading,
        ["orderedList"] = ElementType.OrderedList,
        ["unorderedList"] = ElementType.UnorderedList,
        ["listItem"] = ElementType.ListItem,
        ["header"] = ElementType.Header,
        ["footer"] = ElementType.Footer,
        ["caption"] = ElementType.Caption,
        ["annotation"] = ElementType.Annotation,
        ["table"] = ElementType.Table,
        ["picture"] = ElementType.Picture,
        ["chart"] = ElementType.Chart,
        ["diagram"] = ElementType.Diagram,
        ["form"] = ElementType.Form,
        ["formField"] = ElementType.FormField,
        ["formula"] = ElementType.Formula
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, FormFieldType> FieldTypes = new Dictionary<string, FormFieldType>(StringComparer.Ordinal)
    {
        ["text"] = FormFieldType.Text,
        ["checkbox"] = FormFieldType.Checkbox,
        ["radio"] = FormFieldType.Radio,
        ["choice"] = FormFieldType.Choice,
        ["signature"] = FormFieldType.Signature,
        ["button"] = FormFieldType.Button
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, ChartValueKind> ValueKinds = new Dictionary<string, ChartValueKind>(StringComparer.Ordinal)
    {
        ["exact"] = ChartValueKind.Exact,
        ["estimated"] = ChartValueKind.Estimated,
        ["unknown"] = ChartValueKind.Unknown
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly string[] Categories =
    [
        "text", "text", "text", "text", "text", "text", "text", "text", "text",
        "table", "figure", "figure", "figure", "text", "text", "text", "text"
    ];

    public static VisionResponse Map(VisionDocumentDto document, VisionRequest request)
    {
        if (!string.Equals(document.Contract, "helix.vision.v2", StringComparison.Ordinal)
            && !string.Equals(document.Contract, "helix.vision.v3", StringComparison.Ordinal))
            Fail("Vision response does not match contract helix.vision.v2 or helix.vision.v3.");

        var interpretation = document.Interpretation ?? "";
        var blocks = document.Blocks ?? [];
        if (request.Kind == VisionRequestKind.Figure)
        {
            if (blocks.Count == 0 && string.IsNullOrWhiteSpace(interpretation))
                Fail("Figure vision response contained no interpretation or blocks.");
        }
        else if (blocks.Count == 0)
        {
            Fail("Vision response contained no blocks.");
        }

        if (blocks.Count > MaxBlocks)
            Fail("Vision response exceeded the maximum block count.");

        var mapped = new Block[blocks.Count];
        var count = 0;
        for (var i = 0; i < blocks.Count; i++)
            mapped[i] = MapBlock(blocks[i], request, document.ModelVersion ?? "", depth: 1, ref count);

        return new VisionResponse([.. mapped], interpretation, document.ModelVersion ?? "");
    }

    private static Block MapBlock(VisionBlockDto dto, VisionRequest request, string modelVersion, int depth, ref int count)
    {
        if (depth > MaxDepth)
            Fail("Vision response exceeded the maximum nesting depth.");
        count++;
        if (count > MaxBlocks)
            Fail("Vision response exceeded the maximum block count.");

        var type = RequireType(dto.Type);
        var confidence = RequireConfidence(dto.Confidence, "block");
        var bounds = RequireBox(dto.Box, request.Image.Width, request.Image.Height, "block");
        var handwriting = ParseHandwriting(dto.Handwriting);
        var provenance = ProvenanceOf(modelVersion, dto.Language, handwriting);
        var children = MapChildren(dto.Children, request, modelVersion, depth, ref count);
        var cells = MapCells(dto.Cells, request, modelVersion, depth, ref count);
        var text = dto.Text ?? "";

        return new Block
        {
            Id = dto.Id ?? "",
            ParentId = "",
            Kind = Categories[(int)type],
            Type = type,
            Text = text,
            Bounds = bounds,
            Confidence = confidence,
            Provenance = provenance,
            ReadingOrder = 0,
            Cells = cells,
            Interpretation = "",
            Chart = MapChart(dto.Chart, request, modelVersion),
            TextContent = MapText(dto, type, handwriting, request),
            Image = MapImage(dto.Image, type),
            Diagram = MapDiagram(dto.Diagram, request, modelVersion),
            Form = MapForm(dto.Form, request, modelVersion),
            Formula = type == ElementType.Formula
                ? new FormulaContent { Text = text, Linear = text, Bounds = bounds, Displayed = true }
                : null!,
            Message = null!,
            Children = children
        };
    }

    private static Block[] MapChildren(List<VisionBlockDto>? children, VisionRequest request, string modelVersion, int depth, ref int count)
    {
        if (children is null || children.Count == 0)
            return [];
        var mapped = new Block[children.Count];
        for (var i = 0; i < children.Count; i++)
            mapped[i] = MapBlock(children[i], request, modelVersion, depth + 1, ref count);
        return mapped;
    }

    private static TableCell[] MapCells(List<VisionCellDto>? cells, VisionRequest request, string modelVersion, int depth, ref int count)
    {
        if (cells is null || cells.Count == 0)
            return [];
        var mapped = new TableCell[cells.Count];
        for (var i = 0; i < cells.Count; i++)
        {
            var cell = cells[i];
            var row = RequireNonNegative(cell.Row, "cell.row");
            var column = RequireNonNegative(cell.Column, "cell.column");
            var rowSpan = RequirePositive(cell.RowSpan ?? 1, "cell.rowSpan");
            var columnSpan = RequirePositive(cell.ColumnSpan ?? 1, "cell.columnSpan");
            mapped[i] = new TableCell
            {
                Row = row,
                Column = column,
                RowSpan = rowSpan,
                ColumnSpan = columnSpan,
                IsHeader = cell.IsHeader ?? false,
                Text = cell.Text ?? "",
                Confidence = RequireConfidence(cell.Confidence, "cell"),
                Bounds = RequireBox(cell.Box, request.Image.Width, request.Image.Height, "cell"),
                Provenance = ProvenanceOf(modelVersion, null, null),
                Content = MapChildren(cell.Content, request, modelVersion, depth, ref count)
            };
        }
        return mapped;
    }

    private static TextContent? MapText(VisionBlockDto dto, ElementType type, bool? handwriting, VisionRequest request)
    {
        if (!IsText(type) && dto.Lines is null && dto.Language is null && handwriting is null)
            return null;

        var lines = dto.Lines ?? [];
        var mapped = new TextLine[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var spans = line.Spans ?? [];
            var mappedSpans = new TextSpan[spans.Count];
            for (var s = 0; s < spans.Count; s++)
            {
                mappedSpans[s] = new TextSpan
                {
                    Text = spans[s].Text ?? "",
                    Bounds = spans[s].Box is null ? BoundingBox.Empty : RequireBox(spans[s].Box, request.Image.Width, request.Image.Height, "span"),
                    Confidence = RequireConfidence(spans[s].Confidence, "span"),
                    Provenance = ProvenanceOf("", dto.Language, handwriting),
                    Formatting = new TextFormatting
                    {
                        Bold = spans[s].Bold == true,
                        Italic = spans[s].Italic == true,
                        Underline = spans[s].Underline == true,
                        FontName = spans[s].Formula == true ? "formula" : "",
                        FontSize = 0
                    }
                };
            }
            mapped[i] = new TextLine
            {
                Text = line.Text ?? "",
                Bounds = line.Box is null ? BoundingBox.Empty : RequireBox(line.Box, request.Image.Width, request.Image.Height, "line"),
                Confidence = RequireConfidence(line.Confidence, "line"),
                Spans = mappedSpans
            };
        }

        return new TextContent
        {
            Level = dto.Level ?? (type == ElementType.Heading ? 1 : 0),
            IndentLevel = 0,
            Language = dto.Language ?? "",
            IsHandwritten = handwriting ?? false,
            Lines = mapped
        };
    }

    private static ChartInfo? MapChart(VisionChartDto? chart, VisionRequest request, string modelVersion)
    {
        if (chart is null)
            return null;
        var series = chart.Series ?? [];
        var mappedSeries = new ChartSeries[series.Count];
        for (var i = 0; i < series.Count; i++)
        {
            var points = series[i].Points ?? [];
            var mappedPoints = new ChartPoint[points.Count];
            for (var p = 0; p < points.Count; p++)
            {
                var point = points[p];
                mappedPoints[p] = new ChartPoint
                {
                    Category = point.Category ?? "",
                    X = point.X.HasValue ? (float)point.X.Value : null,
                    Y = point.Y.HasValue ? (float)point.Y.Value : null,
                    Label = point.Label ?? "",
                    ValueKind = RequireValueKind(point.ValueKind),
                    Confidence = RequireConfidence(point.Confidence, "chart point"),
                    Bounds = point.Box is null ? BoundingBox.Empty : RequireBox(point.Box, request.Image.Width, request.Image.Height, "chart point"),
                    Provenance = ProvenanceOf(modelVersion, null, null)
                };
            }
            mappedSeries[i] = new ChartSeries { Name = series[i].Name ?? "", Points = mappedPoints };
        }

        return new ChartInfo
        {
            ChartType = chart.ChartType ?? "",
            Title = chart.Title ?? "",
            XAxis = MapAxis(chart.XAxis),
            YAxis = MapAxis(chart.YAxis),
            Legend = chart.Legend is null ? [] : [.. chart.Legend],
            Series = mappedSeries
        };
    }

    private static ChartAxis MapAxis(VisionAxisDto? axis) => new()
    {
        Title = axis?.Title ?? "",
        Unit = axis?.Unit ?? "",
        Minimum = axis?.Minimum is { } min ? (float)min : null,
        Maximum = axis?.Maximum is { } max ? (float)max : null
    };

    private static DiagramContent? MapDiagram(VisionDiagramDto? diagram, VisionRequest request, string modelVersion)
    {
        if (diagram is null)
            return null;
        var nodes = diagram.Nodes ?? [];
        var edges = diagram.Edges ?? [];
        var mappedNodes = new DiagramNode[nodes.Count];
        for (var i = 0; i < nodes.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(nodes[i].Id))
                Fail("Diagram node id is required.");
            mappedNodes[i] = new DiagramNode
            {
                Id = nodes[i].Id!,
                Label = nodes[i].Label ?? "",
                Bounds = RequireBox(nodes[i].Box, request.Image.Width, request.Image.Height, "diagram node"),
                Confidence = RequireConfidence(nodes[i].Confidence, "diagram node"),
                Provenance = ProvenanceOf(modelVersion, null, null)
            };
        }
        var mappedEdges = new DiagramEdge[edges.Count];
        for (var i = 0; i < edges.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(edges[i].From) || string.IsNullOrWhiteSpace(edges[i].To))
                Fail("Diagram edge endpoints are required.");
            mappedEdges[i] = new DiagramEdge
            {
                From = edges[i].From!,
                To = edges[i].To!,
                Label = edges[i].Label ?? "",
                Directed = edges[i].Directed ?? true,
                Confidence = RequireConfidence(edges[i].Confidence, "diagram edge"),
                Provenance = ProvenanceOf(modelVersion, null, null)
            };
        }
        return new DiagramContent { Nodes = mappedNodes, Edges = mappedEdges };
    }

    private static FormContent? MapForm(VisionFormDto? form, VisionRequest request, string modelVersion)
    {
        if (form is null)
            return null;
        var fields = form.Fields ?? [];
        var mapped = new FormField[fields.Count];
        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            mapped[i] = new FormField
            {
                Id = field.Id ?? "",
                Name = field.Name ?? "",
                Label = field.Label ?? "",
                FieldType = RequireFieldType(field.FieldType),
                Value = field.Value ?? "",
                Options = field.Options is null ? [] : [.. field.Options],
                Selected = field.Selected,
                IsEmpty = field.IsEmpty ?? string.IsNullOrEmpty(field.Value),
                Bounds = RequireBox(field.Box, request.Image.Width, request.Image.Height, "form field"),
                LabelBounds = field.LabelBox is null ? BoundingBox.Empty : RequireBox(field.LabelBox, request.Image.Width, request.Image.Height, "form label"),
                Confidence = RequireConfidence(field.Confidence, "form field"),
                Provenance = ProvenanceOf(modelVersion, null, null)
            };
        }
        return new FormContent { Name = form.Name ?? "", Fields = mapped };
    }

    private static ImageContent? MapImage(VisionImageDto? image, ElementType type)
    {
        if (image is null && type != ElementType.Picture)
            return null;
        return new ImageContent
        {
            Data = [],
            MediaType = "",
            Width = 0,
            Height = 0,
            AlternativeText = image?.AlternativeText ?? ""
        };
    }

    private static ElementType RequireType(string? type)
    {
        if (type is null || !Types.TryGetValue(type, out var value))
            Fail($"Vision block type '{type}' is not part of helix.vision.v2.");
        return Types[type!];
    }

    private static FormFieldType RequireFieldType(string? type)
    {
        if (type is null || !FieldTypes.TryGetValue(type, out var value))
            Fail($"Form field type '{type}' is not part of helix.vision.v2.");
        return FieldTypes[type!];
    }

    private static ChartValueKind RequireValueKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
            return ChartValueKind.Unknown;
        if (!ValueKinds.TryGetValue(kind, out var value))
            Fail($"Chart value kind '{kind}' is not part of helix.vision.v2.");
        return ValueKinds[kind];
    }

    private static bool? ParseHandwriting(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (value == "handwritten")
            return true;
        if (value == "printed")
            return false;
        Fail("Handwriting label must be 'printed' or 'handwritten'.");
        return null;
    }

    private static double RequireConfidence(double? value, string name)
    {
        var confidence = value ?? 0.5;
        if (double.IsNaN(confidence) || confidence < 0 || confidence > 1)
            Fail($"Vision {name} confidence must be between 0 and 1.");
        return confidence;
    }

    private static BoundingBox RequireBox(double[]? box, int width, int height, string name)
    {
        if (box is null || box.Length != 4)
            Fail($"Vision {name} box must be [x, y, width, height].");
        foreach (var value in box!)
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value < 0 || value > 1)
                Fail($"Vision {name} box values must be normalized 0..1.");
        }
        if (box[0] + box[2] > 1.0001 || box[1] + box[3] > 1.0001)
            Fail($"Vision {name} box extends outside the image.");
        return new BoundingBox
        {
            X = box[0] * width,
            Y = box[1] * height,
            Width = box[2] * width,
            Height = box[3] * height
        };
    }

    private static int RequireNonNegative(int? value, string name)
    {
        if (value is null || value < 0)
            Fail($"Vision {name} must be a non-negative integer.");
        return value!.Value;
    }

    private static int RequirePositive(int value, string name)
    {
        if (value < 1)
            Fail($"Vision {name} must be a positive integer.");
        return value;
    }

    private static bool IsText(ElementType type) => Categories[(int)type] == "text" && type is not ElementType.Form and not ElementType.FormField;

    private static Provenance ProvenanceOf(string modelVersion, string? language, bool? handwriting)
    {
        var notes = handwriting is null
            ? Array.Empty<string>()
            : [handwriting.Value ? "handwritten" : "printed"];
        return new Provenance
        {
            Sources = ["vision"],
            Preprocessing = [],
            ModelVersion = modelVersion,
            Contributions = [new SourceContribution { Source = "vision", Preprocessing = [], ModelVersion = modelVersion }],
            Language = language ?? "",
            Notes = notes
        };
    }

    private static void Fail(string message) =>
        throw new HelixException(HelixErrorKind.VisionEndpointFailure, message);
}
