using Helix.Adapters.Contracts;
using Helix.Adapters.Runtime;

namespace Helix.Adapters.Imaging;

internal sealed class GrayPlane
{
    public GrayPlane(int width, int height)
    {
        Width = width;
        Height = height;
        Data = GC.AllocateUninitializedArray<byte>(checked(width * height));
    }

    public int Width { get; }
    public int Height { get; }
    public byte[] Data { get; }
    public Span<byte> Pixels => Data.AsSpan(0, Width * Height);
    public Span<byte> Row(int y) => Pixels.Slice(y * Width, Width);

    public static GrayPlane FromRaster(Raster raster, IPixelKernels kernels, ExecutionRuntime runtime, CancellationToken cancellationToken)
    {
        var plane = new GrayPlane(raster.Width, raster.Height);
        runtime.ForRows(raster.Width, raster.Height, cancellationToken, (start, end) =>
        {
            for (var y = start; y < end; y++)
                kernels.Luminance(raster.Row(y), plane.Row(y));
        });
        return plane;
    }

    public Raster ToRaster(Raster sibling, IPixelKernels kernels, ExecutionRuntime runtime, CancellationToken cancellationToken)
    {
        var raster = sibling.Sibling(Width, Height, false);
        runtime.ForRows(Width, Height, cancellationToken, (start, end) =>
        {
            for (var y = start; y < end; y++)
                kernels.ToBgra(Row(y), raster.Row(y));
        });
        return raster;
    }

    public GrayPlane Downsample(int maxEdge)
    {
        var edge = Math.Max(Width, Height);
        if (edge <= maxEdge) return this;
        var scale = maxEdge / (double)edge;
        var width = Math.Max(1, (int)Math.Round(Width * scale));
        var height = Math.Max(1, (int)Math.Round(Height * scale));
        var dest = new GrayPlane(width, height);
        for (var y = 0; y < height; y++)
        {
            var srcY = Math.Min(Height - 1, (int)(y / scale));
            var src = Row(srcY);
            var dst = dest.Row(y);
            for (var x = 0; x < width; x++)
                dst[x] = src[Math.Min(Width - 1, (int)(x / scale))];
        }
        return dest;
    }
}

internal static class PixelMath
{
    public static byte Sample(Raster raster, double x, double y)
    {
        SampleBgra(raster, x, y, out _, out _, out _, out var a);
        return a;
    }

    public static void SampleBgra(Raster raster, double x, double y, out byte b, out byte g, out byte r, out byte a)
    {
        x = Math.Clamp(x, 0, raster.Width - 1);
        y = Math.Clamp(y, 0, raster.Height - 1);
        var x0 = (int)Math.Floor(x);
        var y0 = (int)Math.Floor(y);
        var x1 = Math.Min(raster.Width - 1, x0 + 1);
        var y1 = Math.Min(raster.Height - 1, y0 + 1);
        var fx = x - x0;
        var fy = y - y0;
        var p00 = raster.Row(y0);
        var p10 = raster.Row(y1);
        b = Lerp(p00[x0 * 4], p00[x1 * 4], p10[x0 * 4], p10[x1 * 4], fx, fy);
        g = Lerp(p00[x0 * 4 + 1], p00[x1 * 4 + 1], p10[x0 * 4 + 1], p10[x1 * 4 + 1], fx, fy);
        r = Lerp(p00[x0 * 4 + 2], p00[x1 * 4 + 2], p10[x0 * 4 + 2], p10[x1 * 4 + 2], fx, fy);
        a = Lerp(p00[x0 * 4 + 3], p00[x1 * 4 + 3], p10[x0 * 4 + 3], p10[x1 * 4 + 3], fx, fy);
    }

    public static Raster Warp(Raster source, int width, int height, Transform toSource, ExecutionRuntime runtime, CancellationToken cancellationToken)
    {
        var dest = source.Sibling(width, height, false);
        runtime.ForRows(width, height, cancellationToken, (start, end) =>
        {
            for (var y = start; y < end; y++)
            {
                var row = dest.Row(y);
                for (var x = 0; x < width; x++)
                {
                    var (sx, sy) = toSource.Map(x + 0.5, y + 0.5);
                    SampleBgra(source, sx - 0.5, sy - 0.5, out var b, out var g, out var r, out var a);
                    var i = x * 4;
                    row[i] = b;
                    row[i + 1] = g;
                    row[i + 2] = r;
                    row[i + 3] = a;
                }
            }
        });
        return dest;
    }

    private static byte Lerp(byte c00, byte c10, byte c01, byte c11, double fx, double fy)
    {
        var a = c00 + (c10 - c00) * fx;
        var b = c01 + (c11 - c01) * fx;
        return (byte)Math.Clamp(Math.Round(a + (b - a) * fy), 0, 255);
    }
}
