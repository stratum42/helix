using Helix;

namespace Helix.Adapters.Sources;

internal static class NativeBlocks
{
    public static Provenance Source(string name) => new()
    {
        Sources = [name],
        Preprocessing = [],
        ModelVersion = "",
        Contributions =
        [
            new SourceContribution
            {
                Source = name,
                Preprocessing = [],
                ModelVersion = ""
            }
        ],
        Language = "",
        Notes = []
    };

    public static string Category(ElementType type) => type switch
    {
        ElementType.Table => "table",
        ElementType.Picture or ElementType.Chart or ElementType.Diagram => "figure",
        _ => "text"
    };

    public static TextFormatting Format(bool bold, bool italic, bool underline, string? fontName, double fontSize) => new()
    {
        Bold = bold,
        Italic = italic,
        Underline = underline,
        FontName = fontName ?? "",
        FontSize = fontSize
    };

    public static TextSpan Span(string text, BoundingBox bounds, Provenance provenance, TextFormatting formatting) => new()
    {
        Text = text,
        Bounds = bounds,
        Confidence = 1,
        Provenance = provenance,
        Formatting = formatting
    };

    public static TextLine Line(string text, BoundingBox bounds, TextSpan[] spans) => new()
    {
        Text = text,
        Bounds = bounds,
        Confidence = 1,
        Spans = spans
    };

    public static TextContent Text(int level, TextLine[] lines) => new()
    {
        Level = level,
        IndentLevel = 0,
        Language = "",
        IsHandwritten = false,
        Lines = lines
    };

    public static Block Create(
        string id,
        string parentId,
        ElementType type,
        string text,
        BoundingBox bounds,
        Provenance provenance,
        int readingOrder,
        TableCell[]? cells = null,
        TextContent? textContent = null,
        ImageContent? image = null,
        ChartInfo? chart = null,
        DiagramContent? diagram = null,
        FormContent? form = null,
        Block[]? children = null,
        double confidence = 1) => new()
    {
        Id = id,
        ParentId = parentId,
        Kind = Category(type),
        Type = type,
        Text = text ?? "",
        Bounds = bounds,
        Confidence = confidence,
        Provenance = provenance,
        ReadingOrder = readingOrder,
        Cells = cells ?? [],
        Interpretation = "",
        Chart = chart!,
        TextContent = textContent!,
        Image = image!,
        Diagram = diagram!,
        Form = form!,
        Children = children ?? []
    };

    public static BoundingBox Box(double x, double y, double width, double height) => new()
    {
        X = x,
        Y = y,
        Width = Math.Max(0, width),
        Height = Math.Max(0, height)
    };

    public static bool Overlaps(BoundingBox a, BoundingBox b, double padding = 0)
    {
        var intersection = a.Intersection(new BoundingBox
        {
            X = b.X - padding,
            Y = b.Y - padding,
            Width = b.Width + padding * 2,
            Height = b.Height + padding * 2
        });
        return intersection.Area > 0;
    }

    public static bool ContainsCenter(BoundingBox outer, BoundingBox inner)
    {
        var cx = inner.X + inner.Width / 2;
        var cy = inner.Y + inner.Height / 2;
        return cx >= outer.X && cx <= outer.Right && cy >= outer.Y && cy <= outer.Bottom;
    }
}
