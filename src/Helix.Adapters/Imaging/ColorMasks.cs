using Helix;
using Helix.Adapters.Runtime;

namespace Helix.Adapters.Imaging;

public sealed record MaskVariant(string Name, Raster Image) : IDisposable
{
    public void Dispose() => Image.Dispose();
}

public static class ColorMasks
{
    private static readonly (string Name, int Channel)[] Channels =
    [
        ("red", 2),
        ("green", 1),
        ("blue", 0)
    ];

    public static IReadOnlyList<MaskVariant> Create(
        Raster color,
        IReadOnlyList<InkColorMask> custom,
        ExecutionRuntime runtime,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(color);
        ArgumentNullException.ThrowIfNull(runtime);
        custom ??= [];
        ct.ThrowIfCancellationRequested();

        var variants = new List<MaskVariant>();
        var fingerprints = new HashSet<ulong>();
        try
        {
            foreach (var (name, channel) in Channels)
            {
                var mask = ChannelMask(color, channel, runtime, ct);
                if (!TryAdd(variants, fingerprints, name, mask))
                    mask.Dispose();
            }

            foreach (var ink in custom)
            {
                ct.ThrowIfCancellationRequested();
                if (ink is null || string.IsNullOrWhiteSpace(ink.Name)) continue;
                var mask = CustomMask(color, ink, runtime, ct);
                if (!TryAdd(variants, fingerprints, ink.Name, mask))
                    mask.Dispose();
            }

            return variants;
        }
        catch
        {
            foreach (var variant in variants)
                variant.Dispose();
            throw;
        }
    }

    private static Raster ChannelMask(Raster color, int channel, ExecutionRuntime runtime, CancellationToken ct)
    {
        var plane = new GrayPlane(color.Width, color.Height);
        runtime.ForRows(color.Width, color.Height, ct, (start, end) =>
        {
            for (var y = start; y < end; y++)
                runtime.Kernels.Channel(color.Row(y), plane.Row(y), channel);
        });
        AdaptiveThreshold(plane, runtime, ct);
        return plane.ToRaster(color, runtime.Kernels, runtime, ct);
    }

    private static Raster CustomMask(Raster color, InkColorMask ink, ExecutionRuntime runtime, CancellationToken ct)
    {
        var plane = new GrayPlane(color.Width, color.Height);
        var tolerance = Math.Max(1, ink.Tolerance);
        runtime.ForRows(color.Width, color.Height, ct, (start, end) =>
        {
            for (var y = start; y < end; y++)
                runtime.Kernels.ColorMask(color.Row(y), plane.Row(y), ink.Red, ink.Green, ink.Blue, tolerance);
        });
        return plane.ToRaster(color, runtime.Kernels, runtime, ct);
    }

    private static void AdaptiveThreshold(GrayPlane plane, ExecutionRuntime runtime, CancellationToken ct)
    {
        const int tileSize = 64;
        var columns = (plane.Width + tileSize - 1) / tileSize;
        var rows = (plane.Height + tileSize - 1) / tileSize;
        var thresholds = new byte[columns * rows];
        var global = new int[256];
        foreach (var value in plane.Data)
            global[value]++;
        var globalThreshold = Otsu(global, plane.Data.Length);

        runtime.ForRows(plane.Width, rows, ct, (start, end) =>
        {
            var histogram = new int[256];
            for (var tileY = start; tileY < end; tileY++)
            {
                var top = Math.Max(0, tileY * tileSize - tileSize / 2);
                var bottom = Math.Min(plane.Height, (tileY + 1) * tileSize + tileSize / 2);
                for (var tileX = 0; tileX < columns; tileX++)
                {
                    var left = Math.Max(0, tileX * tileSize - tileSize / 2);
                    var right = Math.Min(plane.Width, (tileX + 1) * tileSize + tileSize / 2);
                    Array.Clear(histogram);
                    for (var y = top; y < bottom; y++)
                    {
                        var row = plane.Row(y);
                        for (var x = left; x < right; x++)
                            histogram[row[x]]++;
                    }
                    var count = (bottom - top) * (right - left);
                    var minimum = Array.FindIndex(histogram, value => value > 0);
                    var maximum = Array.FindLastIndex(histogram, value => value > 0);
                    var threshold = maximum - minimum >= 24 ? Otsu(histogram, count)
                        : maximum >= 128 ? 0 : globalThreshold;
                    thresholds[tileY * columns + tileX] = (byte)threshold;
                }
            }
        });

        runtime.ForRows(plane.Width, plane.Height, ct, (start, end) =>
        {
            for (var y = start; y < end; y++)
            {
                var row = plane.Row(y);
                for (var tileX = 0; tileX < columns; tileX++)
                {
                    var left = tileX * tileSize;
                    var length = Math.Min(tileSize, plane.Width - left);
                    var segment = row.Slice(left, length);
                    runtime.Kernels.Threshold(segment, segment, thresholds[(y / tileSize) * columns + tileX]);
                }
            }
        });
    }

    private static int Otsu(int[] histogram, int total)
    {
        long sum = 0;
        for (var i = 0; i < 256; i++) sum += i * histogram[i];
        long sumB = 0;
        var weightB = 0;
        var best = 0.0;
        var threshold = 127;
        for (var t = 0; t < 256; t++)
        {
            weightB += histogram[t];
            if (weightB == 0) continue;
            var weightF = total - weightB;
            if (weightF == 0) break;
            sumB += t * histogram[t];
            var meanB = sumB / (double)weightB;
            var meanF = (sum - sumB) / (double)weightF;
            var between = weightB * (double)weightF * (meanB - meanF) * (meanB - meanF);
            if (between > best)
            {
                best = between;
                threshold = t;
            }
        }
        return threshold;
    }

    private static bool TryAdd(List<MaskVariant> variants, HashSet<ulong> fingerprints, string name, Raster mask)
    {
        var ink = 0;
        var hash = 1469598103934665603UL;
        var pixels = mask.Pixels;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i] < 128) ink++;
            hash ^= pixels[i];
            hash *= 1099511628211UL;
        }
        var coverage = ink / (double)(mask.Width * mask.Height);
        if (coverage < 0.002 || coverage > 0.85) return false;
        if (!fingerprints.Add(hash)) return false;
        variants.Add(new MaskVariant(name, mask));
        return true;
    }
}
