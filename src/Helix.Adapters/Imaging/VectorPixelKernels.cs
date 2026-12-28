using System.Runtime.Intrinsics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Helix.Adapters.Runtime;

namespace Helix.Adapters.Imaging;

internal sealed class VectorKernels128 : ScalarKernels
{
    public override PixelKernelKind Kind => PixelKernelKind.Vector128;
    private const int PixelsPerVector = 128 / 32;
    private static readonly Vector128<byte> ByteMask = Vector128.Create((byte)255);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> LoadPixels(ReadOnlySpan<byte> source, int pixel) =>
        Vector128.Create(MemoryMarshal.Cast<byte, uint>(source.Slice(pixel * 4, PixelsPerVector * 4)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StorePixels(Span<byte> destination, int pixel, Vector128<uint> value) =>
        value.CopyTo(MemoryMarshal.Cast<byte, uint>(destination.Slice(pixel * 4, PixelsPerVector * 4)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void StoreBytes(Span<byte> destination, int offset, Vector128<uint> value)
    {
        var packed = Vector128.Narrow(Vector128.Narrow(value, Vector128<uint>.Zero), Vector128<ushort>.Zero);
        var target = destination.Slice(offset, PixelsPerVector);
        fixed (byte* pointer = target)
        {
            *(uint*)pointer = packed.AsUInt32().ToScalar();
        }
    }

    public override void CompositeOnWhite(Span<byte> bgra)
    {
        var count = bgra.Length / 4;
        var p = 0;
        var mask = Vector128.Create(255u);
        for (; p <= count - PixelsPerVector; p += PixelsPerVector)
        {
            var v = LoadPixels(bgra, p);
            var alpha = v >> 24;
            if (alpha == mask) continue;
            var white = (mask - alpha) * mask + Vector128.Create(127u);
            var b = ((v & mask) * alpha + white) / mask;
            var g = (((v >> 8) & mask) * alpha + white) / mask;
            var r = (((v >> 16) & mask) * alpha + white) / mask;
            StorePixels(bgra, p, b | (g << 8) | (r << 16) | Vector128.Create(0xff000000u));
        }
        base.CompositeOnWhite(bgra[(p * 4)..]);
    }

    public override void Luminance(ReadOnlySpan<byte> bgra, Span<byte> gray)
    {
        var p = 0;
        var mask = Vector128.Create(255u);
        for (; p <= gray.Length - PixelsPerVector; p += PixelsPerVector)
        {
            var v = LoadPixels(bgra, p);
            var value = ((v & mask) * Vector128.Create(29u)
                + ((v >> 8) & mask) * Vector128.Create(150u)
                + ((v >> 16) & mask) * Vector128.Create(77u)
                + Vector128.Create(128u)) >> 8;
            StoreBytes(gray, p, value);
        }
        base.Luminance(bgra[(p * 4)..], gray[p..]);
    }

    public override void Channel(ReadOnlySpan<byte> bgra, Span<byte> destination, int channel)
    {
        var p = 0;
        var mask = Vector128.Create(255u);
        var shift = channel * 8;
        for (; p <= destination.Length - PixelsPerVector; p += PixelsPerVector)
            StoreBytes(destination, p, (LoadPixels(bgra, p) >> shift) & mask);
        base.Channel(bgra[(p * 4)..], destination[p..], channel);
    }

    public override void ApplyLookup(ReadOnlySpan<byte> source, Span<byte> destination, ReadOnlySpan<byte> lookup) =>
        VectorLookup.Apply(source, destination, lookup, Vector128<byte>.Count);

    public override void Invert(Span<byte> gray)
    {
        var i = 0;
        for (; i <= gray.Length - Vector128<byte>.Count; i += Vector128<byte>.Count)
            (ByteMask ^ Vector128.Create<byte>(gray.Slice(i, Vector128<byte>.Count))).CopyTo(gray[i..]);
        base.Invert(gray[i..]);
    }

    public override void Threshold(ReadOnlySpan<byte> source, Span<byte> destination, byte threshold)
    {
        var i = 0;
        var t = Vector128.Create(threshold);
        for (; i <= source.Length - Vector128<byte>.Count; i += Vector128<byte>.Count)
            Vector128.GreaterThan(Vector128.Create(source.Slice(i, Vector128<byte>.Count)), t).CopyTo(destination[i..]);
        base.Threshold(source[i..], destination[i..], threshold);
    }

    public override void ColorMask(ReadOnlySpan<byte> bgra, Span<byte> destination, byte red, byte green, byte blue, int tolerance)
    {
        var p = 0;
        var mask = Vector128.Create(255u);
        var rr = Vector128.Create((int)red);
        var gg = Vector128.Create((int)green);
        var bb = Vector128.Create((int)blue);
        var limit = Vector128.Create(tolerance * tolerance * 3);
        for (; p <= destination.Length - PixelsPerVector; p += PixelsPerVector)
        {
            var v = LoadPixels(bgra, p);
            var b = (v & mask).AsInt32() - bb;
            var g = ((v >> 8) & mask).AsInt32() - gg;
            var r = ((v >> 16) & mask).AsInt32() - rr;
            var distance = b * b + g * g + r * r;
            var outside = Vector128.GreaterThan(distance, limit);
            StoreBytes(destination, p, outside.AsUInt32() & mask);
        }
        base.ColorMask(bgra[(p * 4)..], destination[p..], red, green, blue, tolerance);
    }

    public override void NormalizeIllumination(ReadOnlySpan<byte> source, ReadOnlySpan<byte> background, Span<byte> destination)
    {
        var i = 0;
        for (; i <= source.Length - PixelsPerVector; i += PixelsPerVector)
        {
            var s = LoadBytes(source, i);
            var b = Vector128.Max(LoadBytes(background, i), Vector128.Create(1u));
            var value = Vector128.Min(s * Vector128.Create(255u) / b, Vector128.Create(255u));
            StoreBytes(destination, i, value);
        }
        base.NormalizeIllumination(source[i..], background[i..], destination[i..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe Vector128<uint> LoadBytes(ReadOnlySpan<byte> source, int offset)
    {
        var input = source.Slice(offset, PixelsPerVector);
        fixed (byte* pointer = input)
        {
            var bytes = Vector128.CreateScalar(*(uint*)pointer).AsByte();
            var words = Vector128.WidenLower(bytes);
            return Vector128.WidenLower(words);
        }
    }

    public override void Median3(Raster source, Raster destination, int startRow, int endRow)
    {
        Span<byte> values = stackalloc byte[9];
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
            var x = 1;
            var width = Vector128<byte>.Count;
            for (; x * 4 + 4 + width <= source.Stride; x += width / 4)
            {
                var i = x * 4;
                var p0 = Vector128.Create<byte>(a.Slice(i - 4, width));
                var p1 = Vector128.Create<byte>(a.Slice(i, width));
                var p2 = Vector128.Create<byte>(a.Slice(i + 4, width));
                var p3 = Vector128.Create<byte>(b.Slice(i - 4, width));
                var p4 = Vector128.Create<byte>(b.Slice(i, width));
                var p5 = Vector128.Create<byte>(b.Slice(i + 4, width));
                var p6 = Vector128.Create<byte>(c.Slice(i - 4, width));
                var p7 = Vector128.Create<byte>(c.Slice(i, width));
                var p8 = Vector128.Create<byte>(c.Slice(i + 4, width));

                Sort(ref p0, ref p1); Sort(ref p3, ref p4); Sort(ref p6, ref p7);
                Sort(ref p1, ref p2); Sort(ref p4, ref p5); Sort(ref p7, ref p8);
                Sort(ref p0, ref p1); Sort(ref p3, ref p4); Sort(ref p6, ref p7);
                Sort(ref p0, ref p3); Sort(ref p3, ref p6); Sort(ref p0, ref p3);
                Sort(ref p1, ref p4); Sort(ref p4, ref p7); Sort(ref p1, ref p4);
                Sort(ref p2, ref p5); Sort(ref p5, ref p8); Sort(ref p2, ref p5);
                Sort(ref p2, ref p4); Sort(ref p4, ref p6); Sort(ref p2, ref p4);
                (p4.AsUInt32() | Vector128.Create(0xff000000u)).AsByte().CopyTo(output[i..]);
            }
            for (; x < source.Width - 1; x++)
            {
                for (var k = 0; k < 3; k++)
                {
                    var i = x * 4 + k;
                    values[0] = a[i - 4]; values[1] = a[i]; values[2] = a[i + 4];
                    values[3] = b[i - 4]; values[4] = b[i]; values[5] = b[i + 4];
                    values[6] = c[i - 4]; values[7] = c[i]; values[8] = c[i + 4];
                    values.Sort();
                    output[i] = values[4];
                }
                output[x * 4 + 3] = 255;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Sort(ref Vector128<byte> a, ref Vector128<byte> b)
    {
        var lo = Vector128.Min(a, b);
        b = Vector128.Max(a, b);
        a = lo;
    }

    public override void Gradient(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current, ReadOnlySpan<byte> next, Span<byte> destination)
    {
        if (current.Length == 0) return;
        destination[0] = 0;
        destination[^1] = 0;
        var x = 1;
        var width = Vector128<byte>.Count;
        for (; x + width < current.Length; x += width)
        {
            var right = Vector128.Create(current.Slice(x + 1, width));
            var left = Vector128.Create(current.Slice(x - 1, width));
            var down = Vector128.Create(next.Slice(x, width));
            var up = Vector128.Create(previous.Slice(x, width));
            var dx = Vector128.Max(right, left) - Vector128.Min(right, left);
            var dy = Vector128.Max(down, up) - Vector128.Min(down, up);
            var sum = dx + dy;
            var overflow = Vector128.LessThan(sum, dx);
            (sum | overflow).CopyTo(destination[x..]);
        }
        for (; x < current.Length - 1; x++)
        {
            var dx = Math.Abs(current[x + 1] - current[x - 1]);
            var dy = Math.Abs(next[x] - previous[x]);
            destination[x] = (byte)Math.Min(255, dx + dy);
        }
    }

    public override void ToBgra(ReadOnlySpan<byte> gray, Span<byte> bgra)
    {
        var p = 0;
        for (; p <= gray.Length - PixelsPerVector; p += PixelsPerVector)
        {
            var v = LoadBytes(gray, p);
            StorePixels(bgra, p, v | (v << 8) | (v << 16) | Vector128.Create(0xff000000u));
        }
        base.ToBgra(gray[p..], bgra[(p * 4)..]);
    }
}

internal sealed class VectorKernels256 : ScalarKernels
{
    public override PixelKernelKind Kind => PixelKernelKind.Vector256;
    private const int PixelsPerVector = 256 / 32;
    private static readonly Vector256<byte> ByteMask = Vector256.Create((byte)255);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> LoadPixels(ReadOnlySpan<byte> source, int pixel) =>
        Vector256.Create(MemoryMarshal.Cast<byte, uint>(source.Slice(pixel * 4, PixelsPerVector * 4)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StorePixels(Span<byte> destination, int pixel, Vector256<uint> value) =>
        value.CopyTo(MemoryMarshal.Cast<byte, uint>(destination.Slice(pixel * 4, PixelsPerVector * 4)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void StoreBytes(Span<byte> destination, int offset, Vector256<uint> value)
    {
        var packed = Vector256.Narrow(Vector256.Narrow(value, Vector256<uint>.Zero), Vector256<ushort>.Zero);
        var target = destination.Slice(offset, PixelsPerVector);
        fixed (byte* pointer = target)
        {
            *(ulong*)pointer = packed.AsUInt64().ToScalar();
        }
    }

    public override void CompositeOnWhite(Span<byte> bgra)
    {
        var count = bgra.Length / 4;
        var p = 0;
        var mask = Vector256.Create(255u);
        for (; p <= count - PixelsPerVector; p += PixelsPerVector)
        {
            var v = LoadPixels(bgra, p);
            var alpha = v >> 24;
            if (alpha == mask) continue;
            var white = (mask - alpha) * mask + Vector256.Create(127u);
            var b = ((v & mask) * alpha + white) / mask;
            var g = (((v >> 8) & mask) * alpha + white) / mask;
            var r = (((v >> 16) & mask) * alpha + white) / mask;
            StorePixels(bgra, p, b | (g << 8) | (r << 16) | Vector256.Create(0xff000000u));
        }
        base.CompositeOnWhite(bgra[(p * 4)..]);
    }

    public override void Luminance(ReadOnlySpan<byte> bgra, Span<byte> gray)
    {
        var p = 0;
        var mask = Vector256.Create(255u);
        for (; p <= gray.Length - PixelsPerVector; p += PixelsPerVector)
        {
            var v = LoadPixels(bgra, p);
            var value = ((v & mask) * Vector256.Create(29u)
                + ((v >> 8) & mask) * Vector256.Create(150u)
                + ((v >> 16) & mask) * Vector256.Create(77u)
                + Vector256.Create(128u)) >> 8;
            StoreBytes(gray, p, value);
        }
        base.Luminance(bgra[(p * 4)..], gray[p..]);
    }

    public override void Channel(ReadOnlySpan<byte> bgra, Span<byte> destination, int channel)
    {
        var p = 0;
        var mask = Vector256.Create(255u);
        var shift = channel * 8;
        for (; p <= destination.Length - PixelsPerVector; p += PixelsPerVector)
            StoreBytes(destination, p, (LoadPixels(bgra, p) >> shift) & mask);
        base.Channel(bgra[(p * 4)..], destination[p..], channel);
    }

    public override void ApplyLookup(ReadOnlySpan<byte> source, Span<byte> destination, ReadOnlySpan<byte> lookup) =>
        VectorLookup.Apply(source, destination, lookup, Vector256<byte>.Count);

    public override void Invert(Span<byte> gray)
    {
        var i = 0;
        for (; i <= gray.Length - Vector256<byte>.Count; i += Vector256<byte>.Count)
            (ByteMask ^ Vector256.Create<byte>(gray.Slice(i, Vector256<byte>.Count))).CopyTo(gray[i..]);
        base.Invert(gray[i..]);
    }

    public override void Threshold(ReadOnlySpan<byte> source, Span<byte> destination, byte threshold)
    {
        var i = 0;
        var t = Vector256.Create(threshold);
        for (; i <= source.Length - Vector256<byte>.Count; i += Vector256<byte>.Count)
            Vector256.GreaterThan(Vector256.Create(source.Slice(i, Vector256<byte>.Count)), t).CopyTo(destination[i..]);
        base.Threshold(source[i..], destination[i..], threshold);
    }

    public override void ColorMask(ReadOnlySpan<byte> bgra, Span<byte> destination, byte red, byte green, byte blue, int tolerance)
    {
        var p = 0;
        var mask = Vector256.Create(255u);
        var rr = Vector256.Create((int)red);
        var gg = Vector256.Create((int)green);
        var bb = Vector256.Create((int)blue);
        var limit = Vector256.Create(tolerance * tolerance * 3);
        for (; p <= destination.Length - PixelsPerVector; p += PixelsPerVector)
        {
            var v = LoadPixels(bgra, p);
            var b = (v & mask).AsInt32() - bb;
            var g = ((v >> 8) & mask).AsInt32() - gg;
            var r = ((v >> 16) & mask).AsInt32() - rr;
            var distance = b * b + g * g + r * r;
            var outside = Vector256.GreaterThan(distance, limit);
            StoreBytes(destination, p, outside.AsUInt32() & mask);
        }
        base.ColorMask(bgra[(p * 4)..], destination[p..], red, green, blue, tolerance);
    }

    public override void NormalizeIllumination(ReadOnlySpan<byte> source, ReadOnlySpan<byte> background, Span<byte> destination)
    {
        var i = 0;
        for (; i <= source.Length - PixelsPerVector; i += PixelsPerVector)
        {
            var s = LoadBytes(source, i);
            var b = Vector256.Max(LoadBytes(background, i), Vector256.Create(1u));
            var value = Vector256.Min(s * Vector256.Create(255u) / b, Vector256.Create(255u));
            StoreBytes(destination, i, value);
        }
        base.NormalizeIllumination(source[i..], background[i..], destination[i..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe Vector256<uint> LoadBytes(ReadOnlySpan<byte> source, int offset)
    {
        var input = source.Slice(offset, PixelsPerVector);
        fixed (byte* pointer = input)
        {
            var bytes = Vector128.CreateScalar(*(ulong*)pointer).AsByte();
            var (lower, upper) = Vector128.Widen(bytes);
            return Vector256.Create(Vector128.WidenLower(lower), Vector128.WidenUpper(lower));
        }
    }

    public override void Median3(Raster source, Raster destination, int startRow, int endRow)
    {
        Span<byte> values = stackalloc byte[9];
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
            var x = 1;
            var width = Vector256<byte>.Count;
            for (; x * 4 + 4 + width <= source.Stride; x += width / 4)
            {
                var i = x * 4;
                var p0 = Vector256.Create<byte>(a.Slice(i - 4, width));
                var p1 = Vector256.Create<byte>(a.Slice(i, width));
                var p2 = Vector256.Create<byte>(a.Slice(i + 4, width));
                var p3 = Vector256.Create<byte>(b.Slice(i - 4, width));
                var p4 = Vector256.Create<byte>(b.Slice(i, width));
                var p5 = Vector256.Create<byte>(b.Slice(i + 4, width));
                var p6 = Vector256.Create<byte>(c.Slice(i - 4, width));
                var p7 = Vector256.Create<byte>(c.Slice(i, width));
                var p8 = Vector256.Create<byte>(c.Slice(i + 4, width));

                Sort(ref p0, ref p1); Sort(ref p3, ref p4); Sort(ref p6, ref p7);
                Sort(ref p1, ref p2); Sort(ref p4, ref p5); Sort(ref p7, ref p8);
                Sort(ref p0, ref p1); Sort(ref p3, ref p4); Sort(ref p6, ref p7);
                Sort(ref p0, ref p3); Sort(ref p3, ref p6); Sort(ref p0, ref p3);
                Sort(ref p1, ref p4); Sort(ref p4, ref p7); Sort(ref p1, ref p4);
                Sort(ref p2, ref p5); Sort(ref p5, ref p8); Sort(ref p2, ref p5);
                Sort(ref p2, ref p4); Sort(ref p4, ref p6); Sort(ref p2, ref p4);
                (p4.AsUInt32() | Vector256.Create(0xff000000u)).AsByte().CopyTo(output[i..]);
            }
            for (; x < source.Width - 1; x++)
            {
                for (var k = 0; k < 3; k++)
                {
                    var i = x * 4 + k;
                    values[0] = a[i - 4]; values[1] = a[i]; values[2] = a[i + 4];
                    values[3] = b[i - 4]; values[4] = b[i]; values[5] = b[i + 4];
                    values[6] = c[i - 4]; values[7] = c[i]; values[8] = c[i + 4];
                    values.Sort();
                    output[i] = values[4];
                }
                output[x * 4 + 3] = 255;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Sort(ref Vector256<byte> a, ref Vector256<byte> b)
    {
        var lo = Vector256.Min(a, b);
        b = Vector256.Max(a, b);
        a = lo;
    }

    public override void Gradient(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current, ReadOnlySpan<byte> next, Span<byte> destination)
    {
        if (current.Length == 0) return;
        destination[0] = 0;
        destination[^1] = 0;
        var x = 1;
        var width = Vector256<byte>.Count;
        for (; x + width < current.Length; x += width)
        {
            var right = Vector256.Create(current.Slice(x + 1, width));
            var left = Vector256.Create(current.Slice(x - 1, width));
            var down = Vector256.Create(next.Slice(x, width));
            var up = Vector256.Create(previous.Slice(x, width));
            var dx = Vector256.Max(right, left) - Vector256.Min(right, left);
            var dy = Vector256.Max(down, up) - Vector256.Min(down, up);
            var sum = dx + dy;
            var overflow = Vector256.LessThan(sum, dx);
            (sum | overflow).CopyTo(destination[x..]);
        }
        for (; x < current.Length - 1; x++)
        {
            var dx = Math.Abs(current[x + 1] - current[x - 1]);
            var dy = Math.Abs(next[x] - previous[x]);
            destination[x] = (byte)Math.Min(255, dx + dy);
        }
    }

    public override void ToBgra(ReadOnlySpan<byte> gray, Span<byte> bgra)
    {
        var p = 0;
        for (; p <= gray.Length - PixelsPerVector; p += PixelsPerVector)
        {
            var v = LoadBytes(gray, p);
            StorePixels(bgra, p, v | (v << 8) | (v << 16) | Vector256.Create(0xff000000u));
        }
        base.ToBgra(gray[p..], bgra[(p * 4)..]);
    }
}

internal sealed class VectorKernels512 : ScalarKernels
{
    public override PixelKernelKind Kind => PixelKernelKind.Vector512;
    private const int PixelsPerVector = 512 / 32;
    private static readonly Vector512<byte> ByteMask = Vector512.Create((byte)255);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<uint> LoadPixels(ReadOnlySpan<byte> source, int pixel) =>
        Vector512.Create(MemoryMarshal.Cast<byte, uint>(source.Slice(pixel * 4, PixelsPerVector * 4)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StorePixels(Span<byte> destination, int pixel, Vector512<uint> value) =>
        value.CopyTo(MemoryMarshal.Cast<byte, uint>(destination.Slice(pixel * 4, PixelsPerVector * 4)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void StoreBytes(Span<byte> destination, int offset, Vector512<uint> value)
    {
        var packed = Vector512.Narrow(Vector512.Narrow(value, Vector512<uint>.Zero), Vector512<ushort>.Zero);
        var target = destination.Slice(offset, PixelsPerVector);
        fixed (byte* pointer = target)
        {
            packed.GetLower().GetLower().Store(pointer);
        }
    }

    public override void CompositeOnWhite(Span<byte> bgra)
    {
        var count = bgra.Length / 4;
        var p = 0;
        var mask = Vector512.Create(255u);
        for (; p <= count - PixelsPerVector; p += PixelsPerVector)
        {
            var v = LoadPixels(bgra, p);
            var alpha = v >> 24;
            if (alpha == mask) continue;
            var white = (mask - alpha) * mask + Vector512.Create(127u);
            var b = ((v & mask) * alpha + white) / mask;
            var g = (((v >> 8) & mask) * alpha + white) / mask;
            var r = (((v >> 16) & mask) * alpha + white) / mask;
            StorePixels(bgra, p, b | (g << 8) | (r << 16) | Vector512.Create(0xff000000u));
        }
        base.CompositeOnWhite(bgra[(p * 4)..]);
    }

    public override void Luminance(ReadOnlySpan<byte> bgra, Span<byte> gray)
    {
        var p = 0;
        var mask = Vector512.Create(255u);
        for (; p <= gray.Length - PixelsPerVector; p += PixelsPerVector)
        {
            var v = LoadPixels(bgra, p);
            var value = ((v & mask) * Vector512.Create(29u)
                + ((v >> 8) & mask) * Vector512.Create(150u)
                + ((v >> 16) & mask) * Vector512.Create(77u)
                + Vector512.Create(128u)) >> 8;
            StoreBytes(gray, p, value);
        }
        base.Luminance(bgra[(p * 4)..], gray[p..]);
    }

    public override void Channel(ReadOnlySpan<byte> bgra, Span<byte> destination, int channel)
    {
        var p = 0;
        var mask = Vector512.Create(255u);
        var shift = channel * 8;
        for (; p <= destination.Length - PixelsPerVector; p += PixelsPerVector)
            StoreBytes(destination, p, (LoadPixels(bgra, p) >> shift) & mask);
        base.Channel(bgra[(p * 4)..], destination[p..], channel);
    }

    public override void ApplyLookup(ReadOnlySpan<byte> source, Span<byte> destination, ReadOnlySpan<byte> lookup) =>
        VectorLookup.Apply(source, destination, lookup, Vector512<byte>.Count);

    public override void Invert(Span<byte> gray)
    {
        var i = 0;
        for (; i <= gray.Length - Vector512<byte>.Count; i += Vector512<byte>.Count)
            (ByteMask ^ Vector512.Create<byte>(gray.Slice(i, Vector512<byte>.Count))).CopyTo(gray[i..]);
        base.Invert(gray[i..]);
    }

    public override void Threshold(ReadOnlySpan<byte> source, Span<byte> destination, byte threshold)
    {
        var i = 0;
        var t = Vector512.Create(threshold);
        for (; i <= source.Length - Vector512<byte>.Count; i += Vector512<byte>.Count)
            Vector512.GreaterThan(Vector512.Create(source.Slice(i, Vector512<byte>.Count)), t).CopyTo(destination[i..]);
        base.Threshold(source[i..], destination[i..], threshold);
    }

    public override void ColorMask(ReadOnlySpan<byte> bgra, Span<byte> destination, byte red, byte green, byte blue, int tolerance)
    {
        var p = 0;
        var mask = Vector512.Create(255u);
        var rr = Vector512.Create((int)red);
        var gg = Vector512.Create((int)green);
        var bb = Vector512.Create((int)blue);
        var limit = Vector512.Create(tolerance * tolerance * 3);
        for (; p <= destination.Length - PixelsPerVector; p += PixelsPerVector)
        {
            var v = LoadPixels(bgra, p);
            var b = (v & mask).AsInt32() - bb;
            var g = ((v >> 8) & mask).AsInt32() - gg;
            var r = ((v >> 16) & mask).AsInt32() - rr;
            var distance = b * b + g * g + r * r;
            var outside = Vector512.GreaterThan(distance, limit);
            StoreBytes(destination, p, outside.AsUInt32() & mask);
        }
        base.ColorMask(bgra[(p * 4)..], destination[p..], red, green, blue, tolerance);
    }

    public override void NormalizeIllumination(ReadOnlySpan<byte> source, ReadOnlySpan<byte> background, Span<byte> destination)
    {
        var i = 0;
        for (; i <= source.Length - PixelsPerVector; i += PixelsPerVector)
        {
            var s = LoadBytes(source, i);
            var b = Vector512.Max(LoadBytes(background, i), Vector512.Create(1u));
            var value = Vector512.Min(s * Vector512.Create(255u) / b, Vector512.Create(255u));
            StoreBytes(destination, i, value);
        }
        base.NormalizeIllumination(source[i..], background[i..], destination[i..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe Vector512<uint> LoadBytes(ReadOnlySpan<byte> source, int offset)
    {
        var input = source.Slice(offset, PixelsPerVector);
        fixed (byte* pointer = input)
        {
            var bytes = Vector128.Load(pointer);
            var (lower, upper) = Vector128.Widen(bytes);
            var (a, b) = Vector128.Widen(lower);
            var (c, d) = Vector128.Widen(upper);
            return Vector512.Create(Vector256.Create(a, b), Vector256.Create(c, d));
        }
    }

    public override void Median3(Raster source, Raster destination, int startRow, int endRow)
    {
        Span<byte> values = stackalloc byte[9];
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
            var x = 1;
            var width = Vector512<byte>.Count;
            for (; x * 4 + 4 + width <= source.Stride; x += width / 4)
            {
                var i = x * 4;
                var p0 = Vector512.Create<byte>(a.Slice(i - 4, width));
                var p1 = Vector512.Create<byte>(a.Slice(i, width));
                var p2 = Vector512.Create<byte>(a.Slice(i + 4, width));
                var p3 = Vector512.Create<byte>(b.Slice(i - 4, width));
                var p4 = Vector512.Create<byte>(b.Slice(i, width));
                var p5 = Vector512.Create<byte>(b.Slice(i + 4, width));
                var p6 = Vector512.Create<byte>(c.Slice(i - 4, width));
                var p7 = Vector512.Create<byte>(c.Slice(i, width));
                var p8 = Vector512.Create<byte>(c.Slice(i + 4, width));

                Sort(ref p0, ref p1); Sort(ref p3, ref p4); Sort(ref p6, ref p7);
                Sort(ref p1, ref p2); Sort(ref p4, ref p5); Sort(ref p7, ref p8);
                Sort(ref p0, ref p1); Sort(ref p3, ref p4); Sort(ref p6, ref p7);
                Sort(ref p0, ref p3); Sort(ref p3, ref p6); Sort(ref p0, ref p3);
                Sort(ref p1, ref p4); Sort(ref p4, ref p7); Sort(ref p1, ref p4);
                Sort(ref p2, ref p5); Sort(ref p5, ref p8); Sort(ref p2, ref p5);
                Sort(ref p2, ref p4); Sort(ref p4, ref p6); Sort(ref p2, ref p4);
                (p4.AsUInt32() | Vector512.Create(0xff000000u)).AsByte().CopyTo(output[i..]);
            }
            for (; x < source.Width - 1; x++)
            {
                for (var k = 0; k < 3; k++)
                {
                    var i = x * 4 + k;
                    values[0] = a[i - 4]; values[1] = a[i]; values[2] = a[i + 4];
                    values[3] = b[i - 4]; values[4] = b[i]; values[5] = b[i + 4];
                    values[6] = c[i - 4]; values[7] = c[i]; values[8] = c[i + 4];
                    values.Sort();
                    output[i] = values[4];
                }
                output[x * 4 + 3] = 255;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Sort(ref Vector512<byte> a, ref Vector512<byte> b)
    {
        var lo = Vector512.Min(a, b);
        b = Vector512.Max(a, b);
        a = lo;
    }

    public override void Gradient(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current, ReadOnlySpan<byte> next, Span<byte> destination)
    {
        if (current.Length == 0) return;
        destination[0] = 0;
        destination[^1] = 0;
        var x = 1;
        var width = Vector512<byte>.Count;
        for (; x + width < current.Length; x += width)
        {
            var right = Vector512.Create(current.Slice(x + 1, width));
            var left = Vector512.Create(current.Slice(x - 1, width));
            var down = Vector512.Create(next.Slice(x, width));
            var up = Vector512.Create(previous.Slice(x, width));
            var dx = Vector512.Max(right, left) - Vector512.Min(right, left);
            var dy = Vector512.Max(down, up) - Vector512.Min(down, up);
            var sum = dx + dy;
            var overflow = Vector512.LessThan(sum, dx);
            (sum | overflow).CopyTo(destination[x..]);
        }
        for (; x < current.Length - 1; x++)
        {
            var dx = Math.Abs(current[x + 1] - current[x - 1]);
            var dy = Math.Abs(next[x] - previous[x]);
            destination[x] = (byte)Math.Min(255, dx + dy);
        }
    }

    public override void ToBgra(ReadOnlySpan<byte> gray, Span<byte> bgra)
    {
        var p = 0;
        for (; p <= gray.Length - PixelsPerVector; p += PixelsPerVector)
        {
            var v = LoadBytes(gray, p);
            StorePixels(bgra, p, v | (v << 8) | (v << 16) | Vector512.Create(0xff000000u));
        }
        base.ToBgra(gray[p..], bgra[(p * 4)..]);
    }
}

internal static class VectorLookup
{
    public static unsafe void Apply(ReadOnlySpan<byte> source, Span<byte> destination, ReadOnlySpan<byte> lookup, int chunk)
    {
        var length = Math.Min(source.Length, destination.Length);
        var i = 0;
        fixed (byte* src = source)
        fixed (byte* dst = destination)
        fixed (byte* lut = lookup)
        {
            if (Avx2.IsSupported && lookup.Length >= 256)
            {
                int* table = stackalloc int[256];
                for (var k = 0; k < 256; k++)
                    table[k] = lut[k];

                for (; i <= length - 8; i += 8)
                    Gather8(src + i, dst + i, table);
            }
            else
            {
                for (; i <= length - chunk; i += chunk)
                {
                    for (var k = 0; k < chunk; k++)
                        dst[i + k] = lut[src[i + k]];
                }
            }

            for (; i < length; i++)
                dst[i] = lut[src[i]];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Gather8(byte* source, byte* destination, int* table)
    {
        ulong packed;
        Unsafe.CopyBlockUnaligned(&packed, source, 8);
        var indices = Avx2.ConvertToVector256Int32(Vector128.CreateScalar(packed).AsByte());
        var gathered = Avx2.GatherVector256(table, indices, 4);
        var shorts = Sse2.PackSignedSaturate(gathered.GetLower(), gathered.GetUpper());
        var bytes = Sse2.PackUnsignedSaturate(shorts, Vector128<short>.Zero);
        Unsafe.CopyBlockUnaligned(destination, &bytes, 8);
    }
}
