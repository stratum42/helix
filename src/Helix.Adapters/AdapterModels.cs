namespace Helix.Adapters;

public enum AdapterFailureKind
{
    ZipBomb,
    ContentDisarm,
    UnsupportedFormat,
    VisionEndpoint,
    Internal
}

public sealed class AdapterException : Exception
{
    public AdapterFailureKind Kind { get; }

    public AdapterException(AdapterFailureKind kind, string message, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
    }
}

public sealed class Box
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }

    public double Right => X + Width;
    public double Bottom => Y + Height;

    public static Box FromEdges(double left, double top, double right, double bottom) =>
        new() { X = left, Y = top, Width = Math.Max(0, right - left), Height = Math.Max(0, bottom - top) };

    public bool Intersects(Box other) =>
        X < other.Right && Right > other.X && Y < other.Bottom && Bottom > other.Y;

    public double IntersectionArea(Box other)
    {
        var left = Math.Max(X, other.X);
        var top = Math.Max(Y, other.Y);
        var right = Math.Min(Right, other.Right);
        var bottom = Math.Min(Bottom, other.Bottom);
        return Math.Max(0, right - left) * Math.Max(0, bottom - top);
    }

    public Box Union(Box other)
    {
        var left = Math.Min(X, other.X);
        var top = Math.Min(Y, other.Y);
        var right = Math.Max(Right, other.Right);
        var bottom = Math.Max(Bottom, other.Bottom);
        return FromEdges(left, top, right, bottom);
    }
}

public sealed class RawCell
{
    public int Row { get; set; }
    public int Column { get; set; }
    public int RowSpan { get; set; } = 1;
    public int ColumnSpan { get; set; } = 1;
    public string Text { get; set; } = "";
    public double Confidence { get; set; } = 1;
    public Box Bounds { get; set; } = new();
}

public sealed class RawBlock
{
    public string Kind { get; set; } = "text";
    public string Text { get; set; } = "";
    public Box Bounds { get; set; } = new();
    public double Confidence { get; set; } = 1;
    public string Source { get; set; } = "native";
    public List<RawCell> Cells { get; set; } = [];
    public string? Interpretation { get; set; }
    public string? ChartType { get; set; }
    public List<string> ChartSeries { get; set; } = [];
    public byte[]? ImageBytes { get; set; }
}

public sealed class RawPage
{
    public int Number { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool NeedsRecognition { get; set; }
    public bool TextLayerReliable { get; set; }
    public List<RawBlock> Blocks { get; set; } = [];
}

public sealed class RawDocument
{
    public string Format { get; set; } = "";
    public List<RawPage> Pages { get; set; } = [];
}

public sealed class OcrToken
{
    public string Text { get; set; } = "";
    public Box Bounds { get; set; } = new();
    public double Confidence { get; set; }
    public string Engine { get; set; } = "";
}

public sealed class PreparedImage
{
    public byte[] Bytes { get; set; } = [];
    public string MediaType { get; set; } = "image/png";
    public int Width { get; set; }
    public int Height { get; set; }
    public double ScaleX { get; set; } = 1;
    public double ScaleY { get; set; } = 1;
}

public sealed class VisionBlock
{
    public string Kind { get; set; } = "text";
    public string Text { get; set; } = "";
    public Box Bounds { get; set; } = new();
    public double Confidence { get; set; }
    public List<RawCell> Cells { get; set; } = [];
}

public sealed class VisionPageResult
{
    public string Contract { get; set; } = "";
    public string? ModelVersion { get; set; }
    public List<VisionBlock> Blocks { get; set; } = [];
    public string? Interpretation { get; set; }
}

public sealed class SanitizedDocument
{
    public string Format { get; set; } = "";
    public byte[] Bytes { get; set; } = [];
}

public sealed class LimitSettings
{
    public long MaxCompressedBytes { get; set; } = 50L * 1024 * 1024;
    public long MaxUncompressedBytes { get; set; } = 200L * 1024 * 1024;
    public double MaxExpansionRatio { get; set; } = 100;
    public int MaxNestingDepth { get; set; } = 3;
    public int MaxEntryCount { get; set; } = 10_000;
}

public sealed class VisionEndpointSettings
{
    public string BaseUrl { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";
    public int? MaxWidth { get; set; }
    public int? MaxHeight { get; set; }
    public int? MaxPixels { get; set; }
    public int? MaxEncodedBytes { get; set; }
    public string Format { get; set; } = "png";
    public int Quality { get; set; } = 85;
    public int QualityFloor { get; set; } = 40;
    public int? LongEdge { get; set; }
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);
    public int RetryLimit { get; set; } = 2;
}

public sealed class RasterImage
{
    public int PageNumber { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public byte[] Bgra { get; set; } = [];
    public int Stride { get; set; }
    public List<string> Preprocessing { get; set; } = [];
}
