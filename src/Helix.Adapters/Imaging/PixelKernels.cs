using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Helix.Adapters.Runtime;

namespace Helix.Adapters.Imaging;

public enum PixelKernelKind
{
    Scalar,
    Vector128,
    Vector256,
    Vector512
}

public interface IPixelKernels
{
    PixelKernelKind Kind { get; }
    void CompositeOnWhite(Span<byte> bgra);
    void Luminance(ReadOnlySpan<byte> bgra, Span<byte> gray);
    void Channel(ReadOnlySpan<byte> bgra, Span<byte> destination, int channel);
    void ApplyLookup(ReadOnlySpan<byte> source, Span<byte> destination, ReadOnlySpan<byte> lookup);
    void Invert(Span<byte> gray);
    void Threshold(ReadOnlySpan<byte> source, Span<byte> destination, byte threshold);
    void ColorMask(ReadOnlySpan<byte> bgra, Span<byte> destination, byte red, byte green, byte blue, int tolerance);
    void NormalizeIllumination(ReadOnlySpan<byte> source, ReadOnlySpan<byte> background, Span<byte> destination);
    void Median3(Raster source, Raster destination, int startRow, int endRow);
    void Gradient(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current, ReadOnlySpan<byte> next, Span<byte> destination);
    void ToBgra(ReadOnlySpan<byte> gray, Span<byte> bgra);
}

public static class PixelKernels
{
    private static readonly IPixelKernels[] Implementations =
    [
        new ScalarKernels(),
        new VectorKernels128(),
        new VectorKernels256(),
        new VectorKernels512()
    ];

    public static IPixelKernels Get(PixelKernelKind kind) => Implementations[(int)kind];

    public static IPixelKernels Select()
    {
        var kind = Vector512.IsHardwareAccelerated ? PixelKernelKind.Vector512
            : Vector256.IsHardwareAccelerated ? PixelKernelKind.Vector256
            : Vector128.IsHardwareAccelerated ? PixelKernelKind.Vector128
            : PixelKernelKind.Scalar;
        return Get(kind);
    }
}

public class ScalarKernels : IPixelKernels
{
    public virtual PixelKernelKind Kind => PixelKernelKind.Scalar;

    public virtual void CompositeOnWhite(Span<byte> bgra)
    {
        for (var i = 0; i < bgra.Length; i += 4)
        {
            var alpha = bgra[i + 3];
            if (alpha == 255) continue;
            var inverse = 255 - alpha;
            bgra[i] = (byte)((bgra[i] * alpha + 255 * inverse + 127) / 255);
            bgra[i + 1] = (byte)((bgra[i + 1] * alpha + 255 * inverse + 127) / 255);
            bgra[i + 2] = (byte)((bgra[i + 2] * alpha + 255 * inverse + 127) / 255);
            bgra[i + 3] = 255;
        }
    }

    public virtual void Luminance(ReadOnlySpan<byte> bgra, Span<byte> gray)
    {
        for (int i = 0, p = 0; p < gray.Length; i += 4, p++)
            gray[p] = (byte)((bgra[i] * 29 + bgra[i + 1] * 150 + bgra[i + 2] * 77 + 128) >> 8);
    }

    public virtual void Channel(ReadOnlySpan<byte> bgra, Span<byte> destination, int channel)
    {
        for (int i = channel, p = 0; p < destination.Length; i += 4, p++)
            destination[p] = bgra[i];
    }

    public virtual void ApplyLookup(ReadOnlySpan<byte> source, Span<byte> destination, ReadOnlySpan<byte> lookup)
    {
        for (var i = 0; i < source.Length; i++)
            destination[i] = lookup[source[i]];
    }

    public virtual void Invert(Span<byte> gray)
    {
        for (var i = 0; i < gray.Length; i++)
            gray[i] = (byte)(255 - gray[i]);
    }

    public virtual void Threshold(ReadOnlySpan<byte> source, Span<byte> destination, byte threshold)
    {
        for (var i = 0; i < source.Length; i++)
            destination[i] = source[i] > threshold ? (byte)255 : (byte)0;
    }

    public virtual void ColorMask(ReadOnlySpan<byte> bgra, Span<byte> destination, byte red, byte green, byte blue, int tolerance)
    {
        var limit = tolerance * tolerance * 3;
        for (int i = 0, p = 0; p < destination.Length; i += 4, p++)
        {
            int b = bgra[i] - blue;
            int g = bgra[i + 1] - green;
            int r = bgra[i + 2] - red;
            destination[p] = b * b + g * g + r * r <= limit ? (byte)0 : (byte)255;
        }
    }

    public virtual void NormalizeIllumination(ReadOnlySpan<byte> source, ReadOnlySpan<byte> background, Span<byte> destination)
    {
        for (var i = 0; i < source.Length; i++)
            destination[i] = (byte)Math.Min(255, source[i] * 255 / Math.Max(1, (int)background[i]));
    }

    public virtual void Median3(Raster source, Raster destination, int startRow, int endRow)
    {
        for (var y = startRow; y < endRow; y++)
        {
            var output = destination.Row(y);
            if (y == 0 || y == source.Height - 1 || source.Width < 3)
            {
                source.Row(y).CopyTo(output);
                continue;
            }
            var a = source.Row(y - 1);
            var b = source.Row(y);
            var c = source.Row(y + 1);
            b[..4].CopyTo(output[..4]);
            b[^4..].CopyTo(output[^4..]);
            for (var x = 1; x < source.Width - 1; x++)
            {
                for (var k = 0; k < 3; k++)
                {
                    var i = x * 4 + k;
                    output[i] = Median9(a[i - 4], a[i], a[i + 4], b[i - 4], b[i], b[i + 4], c[i - 4], c[i], c[i + 4]);
                }
                output[x * 4 + 3] = 255;
            }
        }
    }

    public virtual void Gradient(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current, ReadOnlySpan<byte> next, Span<byte> destination)
    {
        if (current.Length == 0) return;
        destination[0] = 0;
        destination[^1] = 0;
        for (var x = 1; x < current.Length - 1; x++)
        {
            var dx = Math.Abs(current[x + 1] - current[x - 1]);
            var dy = Math.Abs(next[x] - previous[x]);
            destination[x] = (byte)Math.Min(255, dx + dy);
        }
    }

    public virtual void ToBgra(ReadOnlySpan<byte> gray, Span<byte> bgra)
    {
        for (int p = 0, i = 0; p < gray.Length; p++, i += 4)
        {
            bgra[i] = gray[p];
            bgra[i + 1] = gray[p];
            bgra[i + 2] = gray[p];
            bgra[i + 3] = 255;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Median9(byte a, byte b, byte c, byte d, byte e, byte f, byte g, byte h, byte i)
    {
        Sort(ref a, ref b); Sort(ref d, ref e); Sort(ref g, ref h);
        Sort(ref b, ref c); Sort(ref e, ref f); Sort(ref h, ref i);
        Sort(ref a, ref b); Sort(ref d, ref e); Sort(ref g, ref h);
        Sort(ref a, ref d); Sort(ref d, ref g); Sort(ref a, ref d);
        Sort(ref b, ref e); Sort(ref e, ref h); Sort(ref b, ref e);
        Sort(ref c, ref f); Sort(ref f, ref i); Sort(ref c, ref f);
        Sort(ref c, ref e); Sort(ref e, ref g); Sort(ref c, ref e);
        return e;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Sort(ref byte a, ref byte b)
    {
        var lo = Math.Min(a, b);
        b = Math.Max(a, b);
        a = lo;
    }
}
