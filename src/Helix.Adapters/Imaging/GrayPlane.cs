using System.Runtime.Intrinsics;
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

    public GrayPlane Downsample(int maxEdge, ExecutionRuntime runtime, CancellationToken cancellationToken)
    {
        var edge = Math.Max(Width, Height);
        if (edge <= maxEdge) return this;
        var scale = maxEdge / (double)edge;
        var width = Math.Max(1, (int)Math.Round(Width * scale));
        var height = Math.Max(1, (int)Math.Round(Height * scale));
        var dest = new GrayPlane(width, height);
        runtime.ForRows(width, height, cancellationToken, (start, end) =>
        {
            for (var y = start; y < end; y++)
            {
                var srcY = Math.Min(Height - 1, (int)(y / scale));
                var src = Row(srcY);
                var dst = dest.Row(y);
                for (var x = 0; x < width; x++)
                    dst[x] = src[Math.Min(Width - 1, (int)(x / scale))];
            }
        });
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
        var value = SampleVector(raster, x, y);
        b = (byte)value[0];
        g = (byte)value[1];
        r = (byte)value[2];
        a = (byte)value[3];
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
                    var value = SampleVector(source, sx - 0.5, sy - 0.5);
                    var i = x * 4;
                    row[i] = (byte)value[0];
                    row[i + 1] = (byte)value[1];
                    row[i + 2] = (byte)value[2];
                    row[i + 3] = (byte)value[3];
                }
            }
        });
        return dest;
    }

    public static Vector128<float> SampleVector(Raster raster, double x, double y)
    {
        x = Math.Clamp(x, 0, raster.Width - 1);
        y = Math.Clamp(y, 0, raster.Height - 1);
        var x0 = (int)Math.Floor(x);
        var y0 = (int)Math.Floor(y);
        var x1 = Math.Min(raster.Width - 1, x0 + 1);
        var y1 = Math.Min(raster.Height - 1, y0 + 1);
        return LerpBgra(raster.Row(y0), raster.Row(y1), x0, x1, (float)(x - x0), (float)(y - y0));
    }

    public static Vector128<float> LerpBgra(ReadOnlySpan<byte> top, ReadOnlySpan<byte> bottom, int x0, int x1, float fx, float fy)
    {
        var p00 = Vector128.Create((float)top[x0 * 4], top[x0 * 4 + 1], top[x0 * 4 + 2], top[x0 * 4 + 3]);
        var p01 = Vector128.Create((float)top[x1 * 4], top[x1 * 4 + 1], top[x1 * 4 + 2], top[x1 * 4 + 3]);
        var p10 = Vector128.Create((float)bottom[x0 * 4], bottom[x0 * 4 + 1], bottom[x0 * 4 + 2], bottom[x0 * 4 + 3]);
        var p11 = Vector128.Create((float)bottom[x1 * 4], bottom[x1 * 4 + 1], bottom[x1 * 4 + 2], bottom[x1 * 4 + 3]);
        var wx = Vector128.Create(fx);
        var wy = Vector128.Create(fy);
        var upper = p00 + (p01 - p00) * wx;
        var lower = p10 + (p11 - p10) * wx;
        return upper + (lower - upper) * wy + Vector128.Create(0.5f);
    }
}
