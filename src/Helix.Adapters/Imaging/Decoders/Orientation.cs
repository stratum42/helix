using Helix.Adapters.Runtime;

namespace Helix.Adapters.Imaging.Decoders;

/// <summary>Applies the eight EXIF/TIFF orientations and returns an upright raster.</summary>
internal static class Orientation
{
    private readonly record struct Map(bool Swap, Func<int, int, int, int, (int X, int Y)> Source);

    private static readonly Map[] Maps =
    [
        new(false, static (x, y, _, _) => (x, y)),
        new(false, static (x, y, w, _) => (w - 1 - x, y)),
        new(false, static (x, y, w, h) => (w - 1 - x, h - 1 - y)),
        new(false, static (x, y, _, h) => (x, h - 1 - y)),
        new(true, static (x, y, _, _) => (y, x)),
        new(true, static (x, y, _, h) => (y, h - 1 - x)),
        new(true, static (x, y, w, h) => (w - 1 - y, h - 1 - x)),
        new(true, static (x, y, w, _) => (w - 1 - y, x))
    ];

    public static Raster Apply(Raster source, int orientation, ExecutionRuntime runtime, CancellationToken cancellationToken)
    {
        var index = orientation is >= 1 and <= 8 ? orientation - 1 : 0;
        if (index == 0) return source;

        var map = Maps[index];
        var width = map.Swap ? source.Height : source.Width;
        var height = map.Swap ? source.Width : source.Height;
        var dest = source.Sibling(width, height, false);
        try
        {
            runtime.ForRows(width, height, cancellationToken, (start, end) =>
            {
                for (var y = start; y < end; y++)
                {
                    var row = dest.Row(y);
                    for (var x = 0; x < width; x++)
                    {
                        var (sx, sy) = map.Source(x, y, source.Width, source.Height);
                        source.Row(sy).Slice(sx * 4, 4).CopyTo(row.Slice(x * 4, 4));
                    }
                }
            });
            source.Dispose();
            return dest;
        }
        catch
        {
            dest.Dispose();
            throw;
        }
    }

    public static (int Width, int Height) OrientedSize(int width, int height, int orientation) =>
        orientation is >= 5 and <= 8 ? (height, width) : (width, height);
}
