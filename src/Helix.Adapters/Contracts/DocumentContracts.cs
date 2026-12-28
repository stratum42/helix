using System.Collections.Immutable;
using Helix;

namespace Helix.Adapters.Contracts;

public sealed class HelixException(HelixErrorKind kind, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public HelixErrorKind Kind { get; } = kind;
}

public enum DocumentKind
{
    Docx,
    Pdf,
    Jpeg,
    Png,
    Tiff,
    Svg,
    Images
}

public enum RecognitionMode
{
    Native,
    Full,
    Regions
}

/// <summary>Projective transform mapping coordinates from one image space to another.</summary>
public readonly record struct Transform(
    double A, double B, double C,
    double D, double E, double F,
    double G, double H, double I)
{
    public static Transform Identity { get; } = new(1, 0, 0, 0, 1, 0, 0, 0, 1);

    public static Transform Scale(double x, double y) => new(x, 0, 0, 0, y, 0, 0, 0, 1);
    public static Transform Translation(double x, double y) => new(1, 0, x, 0, 1, y, 0, 0, 1);

    public (double X, double Y) Map(double x, double y)
    {
        var w = G * x + H * y + I;
        if (Math.Abs(w) < 1e-12)
            throw new HelixException(HelixErrorKind.InternalFailure, "Coordinate transform produced an invalid point.");
        return ((A * x + B * y + C) / w, (D * x + E * y + F) / w);
    }

    public BoundingBox Map(BoundingBox box)
    {
        var p1 = Map(box.X, box.Y);
        var p2 = Map(box.Right, box.Y);
        var p3 = Map(box.Right, box.Bottom);
        var p4 = Map(box.X, box.Bottom);
        return BoundingBox.FromEdges(
            Math.Min(Math.Min(p1.X, p2.X), Math.Min(p3.X, p4.X)),
            Math.Min(Math.Min(p1.Y, p2.Y), Math.Min(p3.Y, p4.Y)),
            Math.Max(Math.Max(p1.X, p2.X), Math.Max(p3.X, p4.X)),
            Math.Max(Math.Max(p1.Y, p2.Y), Math.Max(p3.Y, p4.Y)));
    }

    /// <summary>Returns a transform that applies this transform first, then <paramref name="next"/>.</summary>
    public Transform Then(Transform next) => new(
        next.A * A + next.B * D + next.C * G,
        next.A * B + next.B * E + next.C * H,
        next.A * C + next.B * F + next.C * I,
        next.D * A + next.E * D + next.F * G,
        next.D * B + next.E * E + next.F * H,
        next.D * C + next.E * F + next.F * I,
        next.G * A + next.H * D + next.I * G,
        next.G * B + next.H * E + next.I * H,
        next.G * C + next.H * F + next.I * I);

    public Transform Inverse()
    {
        var a = E * I - F * H;
        var b = C * H - B * I;
        var c = B * F - C * E;
        var d = F * G - D * I;
        var e = A * I - C * G;
        var f = C * D - A * F;
        var g = D * H - E * G;
        var h = B * G - A * H;
        var i = A * E - B * D;
        var det = A * a + B * d + C * g;
        if (Math.Abs(det) < 1e-12)
            throw new HelixException(HelixErrorKind.InternalFailure, "Coordinate transform is not invertible.");
        return new(a / det, b / det, c / det, d / det, e / det, f / det, g / det, h / det, i / det);
    }
}

public sealed record PageDescriptor(int Index, int Number, double Width, double Height);

public sealed record SourcePage(
    PageDescriptor Descriptor,
    ImmutableArray<Block> Native,
    RecognitionMode Recognition,
    ImmutableArray<BoundingBox> RecognitionRegions);

public sealed record RenderedPage(Runtime.Raster Image, Transform ToPage) : IDisposable
{
    public void Dispose() => Image.Dispose();
}

/// <summary>A fully validated document. Implementations load and render pages on demand.</summary>
public interface IDocumentSource : IDisposable
{
    DocumentKind Kind { get; }
    string Format { get; }
    IReadOnlyList<PageDescriptor> Pages { get; }
    SourcePage LoadPage(int index, CancellationToken cancellationToken);
    RenderedPage RenderPage(int index, CancellationToken cancellationToken);
}

public enum OcrScript
{
    Latin,
    Greek,
    Cyrillic
}

public sealed record RecognizedToken(string Text, BoundingBox Bounds, double Confidence, string Engine, string ModelVersion);

public sealed record OcrHypothesis(string Engine, string Variant, ImmutableArray<RecognizedToken> Tokens, ImmutableArray<string> Preprocessing);

public interface IOcrEngine : IDisposable
{
    string Name { get; }
    OcrHypothesis Recognize(Runtime.Raster image, OcrScript script, CancellationToken cancellationToken);
}

public enum VisionRequestKind
{
    Transcription,
    Figure,
    Handwriting
}

public sealed record EncodedImage(byte[] Data, string MediaType, int Width, int Height);

public sealed record VisionRequest(
    VisionRequestKind Kind,
    EncodedImage Image,
    ImmutableArray<string> Languages);

public sealed record VisionResponse(
    ImmutableArray<Block> Blocks,
    string Interpretation,
    string ModelVersion);

public interface IVisionClient : IDisposable
{
    Task<VisionResponse> SendAsync(VisionRequest request, CancellationToken cancellationToken);
}
