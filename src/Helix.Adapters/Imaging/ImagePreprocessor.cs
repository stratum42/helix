using System.Collections.Immutable;
using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Runtime;

namespace Helix.Adapters.Imaging;

public sealed record PreparedPage(Raster Color, Raster Ocr, Transform ToPage, ImmutableArray<string> Steps, ImageProfile Profile) : IDisposable
{
    public void Dispose()
    {
        Color.Dispose();
        Ocr.Dispose();
    }
}

public interface IImagePreprocessor
{
    PreparedPage Prepare(RenderedPage page, DocumentKind kind, CancellationToken ct);
}

public sealed class ImagePreprocessor : IImagePreprocessor
{
    private readonly HelixConfiguration _config;
    private readonly ExecutionRuntime _runtime;

    public ImagePreprocessor(HelixConfiguration config, ExecutionRuntime runtime)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    }

    public PreparedPage Prepare(RenderedPage page, DocumentKind kind, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);
        ct.ThrowIfCancellationRequested();

        var profile = ResolveProfile(page.Image, kind, ct);
        var working = page.Image.Clone();
        Raster? color = null;
        Raster? ocr = null;
        try
        {
            var prepared = profile == ImageProfile.Photo
                ? PreparePhoto(working, ct)
                : PrepareScreenshot(working, ct);
            color = prepared.Color;
            if (!ReferenceEquals(color, working))
            {
                working.Dispose();
                working = color;
            }

            ocr = BuildOcr(color, profile, prepared.Steps, ct);
            var toPage = prepared.ToSource.Then(page.ToPage);
            return new PreparedPage(color, ocr, toPage, [.. prepared.Steps], profile);
        }
        catch
        {
            ocr?.Dispose();
            if (color is not null && !ReferenceEquals(color, working))
                color.Dispose();
            working?.Dispose();
            throw;
        }
    }

    private ImageProfile ResolveProfile(Raster image, DocumentKind kind, CancellationToken ct)
    {
        if (_config.ImageProfile == ImageProfile.Photo) return ImageProfile.Photo;
        if (_config.ImageProfile == ImageProfile.Screenshot) return ImageProfile.Screenshot;
        if (kind is DocumentKind.Pdf or DocumentKind.Svg) return ImageProfile.Screenshot;
        return Classify(image, ct);
    }

    private ImageProfile Classify(Raster image, CancellationToken ct)
    {
        var gray = GrayPlane.FromRaster(image, _runtime.Kernels, _runtime, ct).Downsample(320, _runtime, ct);
        var histogram = new int[16];
        long sum = 0;
        long sumSq = 0;
        var count = gray.Width * gray.Height;
        var colors = new HashSet<int>();
        for (var y = 0; y < gray.Height; y++)
        {
            var row = gray.Row(y);
            for (var x = 0; x < gray.Width; x++)
            {
                var v = row[x];
                histogram[v >> 4]++;
                sum += v;
                sumSq += v * v;
                if (colors.Count < 64)
                    colors.Add(v);
            }
        }

        var mean = sum / (double)count;
        var variance = sumSq / (double)count - mean * mean;
        var occupied = histogram.Count(v => v > count * 0.01);
        var uniform = variance < 1800 && occupied <= 6;
        return uniform || colors.Count <= 24 ? ImageProfile.Screenshot : ImageProfile.Photo;
    }

    private (Raster Color, Transform ToSource, List<string> Steps) PreparePhoto(Raster image, CancellationToken ct)
    {
        var steps = new List<string>();
        var toSource = Transform.Identity;
        var current = image;

        var perspective = GeometryCorrection.CorrectPerspective(current, _runtime, ct);
        if (perspective.Step is not null)
        {
            if (!ReferenceEquals(perspective.Image, current) && !ReferenceEquals(current, image))
                current.Dispose();
            current = perspective.Image;
            toSource = perspective.ToSource.Then(toSource);
            foreach (var step in perspective.Step.Split(',', StringSplitOptions.RemoveEmptyEntries))
                steps.Add(step);
        }

        var oriented = CorrectQuarterTurn(current, ct);
        if (oriented.Step is not null)
        {
            if (!ReferenceEquals(oriented.Color, current) && !ReferenceEquals(current, image))
                current.Dispose();
            current = oriented.Color;
            toSource = oriented.ToSource.Then(toSource);
            steps.Add(oriented.Step);
        }

        var deskewed = GeometryCorrection.Deskew(current, _runtime, ct);
        if (deskewed.Step is not null)
        {
            if (!ReferenceEquals(deskewed.Image, current) && !ReferenceEquals(current, image))
                current.Dispose();
            current = deskewed.Image;
            toSource = deskewed.ToSource.Then(toSource);
            foreach (var step in deskewed.Step.Split(',', StringSplitOptions.RemoveEmptyEntries))
                steps.Add(step);
        }

        if (steps.Count == 0)
            steps.Add("photo");
        return (current, toSource, steps);
    }

    private (Raster Color, Transform ToSource, string? Step) CorrectQuarterTurn(Raster source, CancellationToken ct)
    {
        var gray = GrayPlane.FromRaster(source, _runtime.Kernels, _runtime, ct).Downsample(480, _runtime, ct);
        double Score(int turns)
        {
            var width = turns % 2 == 0 ? gray.Width : gray.Height;
            var height = turns % 2 == 0 ? gray.Height : gray.Width;
            var rows = new double[height];
            for (var y = 0; y < height; y++)
            {
                var dark = 0;
                for (var x = 0; x < width; x += 2)
                {
                    var (sx, sy) = turns switch
                    {
                        1 => (Math.Clamp(y, 0, gray.Width - 1), Math.Clamp(gray.Height - 1 - x, 0, gray.Height - 1)),
                        2 => (gray.Width - 1 - Math.Clamp(x, 0, gray.Width - 1), gray.Height - 1 - Math.Clamp(y, 0, gray.Height - 1)),
                        3 => (Math.Clamp(gray.Width - 1 - y, 0, gray.Width - 1), Math.Clamp(x, 0, gray.Height - 1)),
                        _ => (Math.Clamp(x, 0, gray.Width - 1), Math.Clamp(y, 0, gray.Height - 1))
                    };
                    if (gray.Row(sy)[sx] < 140) dark++;
                }
                rows[y] = dark;
            }
            var mean = rows.Average();
            return rows.Sum(v => (v - mean) * (v - mean));
        }

        var scores = new[] { Score(0), Score(1), Score(2), Score(3) };
        var best = 0;
        for (var i = 1; i < 4; i++)
            if (scores[i] > scores[best]) best = i;
        if (best == 0 || scores[best] < scores[0] * 1.2)
            return (source, Transform.Identity, null);

        var orientation = best switch { 1 => 8, 2 => 3, _ => 6 };
        var rotated = Decoders.Orientation.Apply(source.Clone(), orientation, _runtime, ct);
        var toSource = best switch
        {
            1 => new Transform(0, -1, source.Width, 1, 0, 0, 0, 0, 1),
            2 => new Transform(-1, 0, source.Width, 0, -1, source.Height, 0, 0, 1),
            _ => new Transform(0, 1, 0, -1, 0, source.Height, 0, 0, 1)
        };
        return (rotated, toSource, "orient");
    }

    private (Raster Color, Transform ToSource, List<string> Steps) PrepareScreenshot(Raster image, CancellationToken ct)
    {
        var steps = new List<string> { "screenshot" };
        var current = image;
        var toSource = Transform.Identity;
        var minEdge = Math.Min(current.Width, current.Height);
        if (minEdge < 900)
        {
            var scale = Math.Min(2.0, 900.0 / minEdge);
            var width = Math.Max(1, (int)Math.Round(current.Width * scale));
            var height = Math.Max(1, (int)Math.Round(current.Height * scale));
            if (width * (long)height <= _config.MaxPagePixels)
            {
                var scaled = RasterCodec.Resize(current, width, height, _runtime);
                if (!ReferenceEquals(current, image))
                    current.Dispose();
                current = scaled;
                toSource = Transform.Scale(1 / scale, 1 / scale);
                steps.Add("upscale");
            }
        }
        return (current, toSource, steps);
    }

    private Raster BuildOcr(Raster color, ImageProfile profile, List<string> steps, CancellationToken ct)
    {
        if (OpenCvBridge.Available)
        {
            try
            {
                return OpenCvAnalysis.Enhance(color, profile, steps, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                steps.Add("skia-fallback");
            }
        }

        GrayPlane gray;
        if (profile == ImageProfile.Photo)
        {
            using var filtered = color.Sibling(color.Width, color.Height, false);
            _runtime.ForRows(color.Width, color.Height, ct, (start, end) =>
                _runtime.Kernels.Median3(color, filtered, start, end));
            gray = GrayPlane.FromRaster(filtered, _runtime.Kernels, _runtime, ct);
            steps.Add("denoise");

            var background = BoxBlur(gray, Math.Max(8, Math.Min(gray.Width, gray.Height) / 30), ct);
            var normalized = new GrayPlane(gray.Width, gray.Height);
            var source = gray;
            _runtime.ForRows(gray.Width, gray.Height, ct, (start, end) =>
            {
                for (var y = start; y < end; y++)
                    _runtime.Kernels.NormalizeIllumination(source.Row(y), background.Row(y), normalized.Row(y));
            });
            gray = normalized;
            steps.Add("illumination");
        }
        else
        {
            gray = GrayPlane.FromRaster(color, _runtime.Kernels, _runtime, ct);
        }

        if (IsDark(gray))
        {
            _runtime.Kernels.Invert(gray.Pixels);
            steps.Add("invert");
        }

        Stretch(gray, _runtime.Kernels);
        steps.Add("contrast");
        return gray.ToRaster(color, _runtime.Kernels, _runtime, ct);
    }

    private GrayPlane BoxBlur(GrayPlane source, int radius, CancellationToken ct)
    {
        var width = source.Width;
        var height = source.Height;
        var horizontal = new int[checked(width * height)];
        _runtime.ForRows(width, height, ct, (start, end) =>
        {
            for (var y = start; y < end; y++)
            {
                var row = source.Row(y);
                var sum = 0;
                for (var x = 0; x <= Math.Min(width - 1, radius); x++)
                    sum += row[x];
                for (var x = 0; x < width; x++)
                {
                    horizontal[y * width + x] = sum;
                    var remove = x - radius;
                    var add = x + radius + 1;
                    if (remove >= 0) sum -= row[remove];
                    if (add < width) sum += row[add];
                }
            }
        });

        var dest = new GrayPlane(width, height);
        _runtime.ForRows(width, height, ct, (start, end) =>
        {
            var sums = new int[width];
            for (var y = Math.Max(0, start - radius); y <= Math.Min(height - 1, start + radius); y++)
                for (var x = 0; x < width; x++)
                    sums[x] += horizontal[y * width + x];

            for (var y = start; y < end; y++)
            {
                var row = dest.Row(y);
                var verticalCount = Math.Min(height - 1, y + radius) - Math.Max(0, y - radius) + 1;
                for (var x = 0; x < width; x++)
                {
                    var horizontalCount = Math.Min(width - 1, x + radius) - Math.Max(0, x - radius) + 1;
                    row[x] = (byte)(sums[x] / (horizontalCount * verticalCount));
                }
                var remove = y - radius;
                var add = y + radius + 1;
                if (remove >= 0)
                    for (var x = 0; x < width; x++)
                        sums[x] -= horizontal[remove * width + x];
                if (add < height)
                    for (var x = 0; x < width; x++)
                        sums[x] += horizontal[add * width + x];
            }
        });
        return dest;
    }

    private static bool IsDark(GrayPlane gray)
    {
        long sum = 0;
        foreach (var value in gray.Data)
            sum += value;
        return sum / (double)gray.Data.Length < 110;
    }

    private static void Stretch(GrayPlane gray, IPixelKernels kernels)
    {
        byte min = 255, max = 0;
        foreach (var value in gray.Data)
        {
            if (value < min) min = value;
            if (value > max) max = value;
        }
        var range = Math.Max(1, max - min);
        Span<byte> lookup = stackalloc byte[256];
        for (var i = 0; i < lookup.Length; i++)
            lookup[i] = (byte)Math.Clamp((i - min) * 255 / range, 0, 255);
        kernels.ApplyLookup(gray.Pixels, gray.Pixels, lookup);
    }
}
