using Helix.Adapters.Imaging;
using Helix.Adapters.Runtime;

namespace Helix.Tests;

public class KernelTests
{
    public static IEnumerable<object[]> Cases()
    {
        foreach (var kind in new[] { PixelKernelKind.Vector128, PixelKernelKind.Vector256, PixelKernelKind.Vector512 })
            foreach (var width in new[] { 1, 2, 3, 4, 7, 8, 15, 16, 17, 31, 32, 33, 65 })
                yield return [kind, width];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Vector_kernels_match_scalar_reference(PixelKernelKind kind, int width)
    {
        var scalar = PixelKernels.Get(PixelKernelKind.Scalar);
        var vector = PixelKernels.Get(kind);
        var random = new Random(width * 31 + (int)kind);
        using var pool = new BufferPool();
        using var source = Raster.Create(pool, width, 4, false);
        random.NextBytes(source.Pixels);
        var input = source.Pixels.ToArray();

        var expected = new byte[width];
        var actual = new byte[width];
        scalar.Luminance(input.AsSpan(0, width * 4), expected);
        vector.Luminance(input.AsSpan(0, width * 4), actual);
        Assert.Equal(expected, actual);

        for (var channel = 0; channel < 3; channel++)
        {
            scalar.Channel(input.AsSpan(0, width * 4), expected, channel);
            vector.Channel(input.AsSpan(0, width * 4), actual, channel);
            Assert.Equal(expected, actual);
        }

        scalar.ColorMask(input.AsSpan(0, width * 4), expected, 100, 120, 140, 100);
        vector.ColorMask(input.AsSpan(0, width * 4), actual, 100, 120, 140, 100);
        Assert.Equal(expected, actual);

        var gray = new byte[width];
        var background = new byte[width];
        random.NextBytes(gray);
        random.NextBytes(background);

        scalar.Threshold(gray, expected, 100);
        vector.Threshold(gray, actual, 100);
        Assert.Equal(expected, actual);

        scalar.NormalizeIllumination(gray, background, expected);
        vector.NormalizeIllumination(gray, background, actual);
        Assert.Equal(expected, actual);

        var gradient = new byte[width];
        scalar.Gradient(background, gray, background, gradient);
        vector.Gradient(background, gray, background, actual);
        Assert.Equal(gradient, actual);

        var a = input.ToArray();
        var b = input.ToArray();
        scalar.CompositeOnWhite(a);
        vector.CompositeOnWhite(b);
        Assert.Equal(a, b);

        a = gray.ToArray();
        b = gray.ToArray();
        scalar.Invert(a);
        vector.Invert(b);
        Assert.Equal(a, b);

        a = new byte[width * 4];
        b = new byte[width * 4];
        scalar.ToBgra(gray, a);
        vector.ToBgra(gray, b);
        Assert.Equal(a, b);

        var lookup = new byte[256];
        for (var i = 0; i < lookup.Length; i++)
            lookup[i] = (byte)(255 - i);
        var stretched = new byte[width];
        var stretchedVector = new byte[width];
        scalar.ApplyLookup(gray, stretched, lookup);
        vector.ApplyLookup(gray, stretchedVector, lookup);
        Assert.Equal(stretched, stretchedVector);
        var inplace = gray.ToArray();
        vector.ApplyLookup(inplace, inplace, lookup);
        Assert.Equal(stretched, inplace);

        using var medianA = source.Sibling(width, 4, false);
        using var medianB = source.Sibling(width, 4, false);
        scalar.Median3(source, medianA, 0, 4);
        vector.Median3(source, medianB, 0, 4);
        Assert.Equal(medianA.Pixels.ToArray(), medianB.Pixels.ToArray());
    }
}
