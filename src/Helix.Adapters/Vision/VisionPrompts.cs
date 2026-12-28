using Helix.Adapters.Contracts;

namespace Helix.Adapters.Vision;

internal static class VisionPrompts
{
    public const string Contract = "helix.vision.v2";

    private static readonly string[] ByKind =
    [
        Transcription,
        Figure,
        Handwriting
    ];

    public const string Transcription =
        """
        Contract helix.vision.v3. A helix.vision.v2 response is also accepted.
        Transcribe the page image into the hierarchical document contract.
        Return only JSON with this shape:
        {"contract":"helix.vision.v3","modelVersion":"<model or unknown>","blocks":[...]}
        Each block has: id, type, text, confidence, box, optional handwriting, language, level, lines, cells, chart, diagram, form, image, children.
        type is one of: paragraph, heading, orderedList, unorderedList, listItem, header, footer, caption, annotation, table, picture, chart, diagram, form, formField, formula.
        A span may include bold, italic, underline, and formula. Keep each formula whole. Keep list markers, including roman numerals and bullets, on the list item.
        box is [x,y,width,height] normalized 0..1 relative to the image you received.
        handwriting is optional and is "printed" or "handwritten".
        Nested content belongs in children or in table cell content. Do not wrap the JSON in markdown.
        """;

    public const string Figure =
        """
        Contract helix.vision.v2. Describe or extract data from this figure, chart, diagram, or embedded image.
        Return only JSON: {"contract":"helix.vision.v2","modelVersion":"<model or unknown>","interpretation":"...","blocks":[...]}
        If the figure is a chart, include a chart object with chartType, title, axes, legend, and series of points.
        If the figure is a diagram, include a diagram object with nodes and edges.
        Boxes are normalized 0..1 relative to the image you received. Do not wrap the JSON in markdown.
        """;

    public const string Handwriting =
        """
        Contract helix.vision.v2. Transcribe handwritten and printed text on this image.
        Return only JSON with this shape:
        {"contract":"helix.vision.v2","modelVersion":"<model or unknown>","blocks":[...]}
        Label each text region with handwriting "printed" or "handwritten" when you can tell.
        Prefer the languages named in the user message when they are supplied.
        Boxes are normalized 0..1 relative to the image you received. Do not wrap the JSON in markdown.
        """;

    public static string For(VisionRequestKind kind)
    {
        var index = (int)kind;
        if ((uint)index >= (uint)ByKind.Length)
            throw new HelixException(HelixErrorKind.InternalFailure, $"Unknown vision request kind '{kind}'.");
        return ByKind[index];
    }
}
