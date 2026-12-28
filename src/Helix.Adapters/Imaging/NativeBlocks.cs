using Helix;
using Helix.Adapters.Contracts;

namespace Helix.Adapters.Imaging;

internal static class NativeBlocks
{
    public static Provenance Source(string name, params string[] notes) => new()
    {
        Sources = [name],
        Preprocessing = [],
        ModelVersion = "",
        Contributions = [new SourceContribution { Source = name, Preprocessing = [], ModelVersion = "" }],
        Language = "",
        Notes = notes
    };

    public static Block Create(ElementType type, string text, BoundingBox bounds, string source, double confidence = 1) => new()
    {
        Id = "",
        ParentId = "",
        Kind = Category(type),
        Type = type,
        Text = text,
        Bounds = bounds,
        Confidence = confidence,
        Provenance = Source(source),
        ReadingOrder = 0,
        Cells = [],
        Interpretation = "",
        Chart = null!,
        TextContent = null!,
        Image = null!,
        Diagram = null!,
        Form = null!,
        Children = []
    };

    public static Block Paragraph(string text, BoundingBox bounds, string source, IReadOnlyList<TextSpan>? spans = null)
    {
        var block = Create(ElementType.Paragraph, text, bounds, source);
        var line = new TextLine
        {
            Text = text,
            Bounds = bounds,
            Confidence = 1,
            Spans = spans?.ToArray() ??
            [
                new TextSpan
                {
                    Text = text,
                    Bounds = bounds,
                    Confidence = 1,
                    Provenance = Source(source),
                    Formatting = new TextFormatting
                    {
                        Bold = false,
                        Italic = false,
                        Underline = false,
                        FontName = "",
                        FontSize = 0
                    }
                }
            ]
        };
        block.TextContent = new TextContent
        {
            Level = 0,
            IndentLevel = 0,
            Language = "",
            IsHandwritten = false,
            Lines = [line]
        };
        return block;
    }

    public static Block Picture(string alternative, BoundingBox bounds, EncodedImage image, string source)
    {
        var block = Create(ElementType.Picture, alternative, bounds, source);
        block.Image = new ImageContent
        {
            Data = image.Data,
            MediaType = image.MediaType,
            Width = image.Width,
            Height = image.Height,
            AlternativeText = alternative
        };
        return block;
    }

    private static string Category(ElementType type) => type switch
    {
        ElementType.Table => "table",
        ElementType.Picture or ElementType.Chart or ElementType.Diagram => "figure",
        _ => "text"
    };
}
