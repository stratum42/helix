using System.Collections.Immutable;
using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Runtime;

namespace Helix.Adapters.Imaging;

public sealed record VisualRegion(ElementType Type, BoundingBox Bounds, double Confidence);

public sealed record RuledLines(ImmutableArray<BoundingBox> Horizontal, ImmutableArray<BoundingBox> Vertical);

public static class VisualAnalysis
{
    public static ImmutableArray<VisualRegion> DetectRegions(
        Raster color,
        ImmutableArray<RecognizedToken> tokens,
        ExecutionRuntime runtime,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(color);
        ArgumentNullException.ThrowIfNull(runtime);
        ct.ThrowIfCancellationRequested();

        if (OpenCvBridge.Available)
        {
            try
            {
                return OpenCvAnalysis.DetectRegions(color, tokens, runtime, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
            }
        }

        var gray = GrayPlane.FromRaster(color, runtime.Kernels, runtime, ct);
        var sample = gray.Downsample(480, runtime, ct);
        var scaleX = color.Width / (double)sample.Width;
        var scaleY = color.Height / (double)sample.Height;
        var mask = new byte[sample.Width * sample.Height];
        for (var i = 0; i < tokens.Length; i++)
        {
            var box = tokens[i].Bounds;
            Fill(mask, sample.Width, sample.Height,
                (int)(box.X / scaleX) - 1, (int)(box.Y / scaleY) - 1,
                (int)Math.Ceiling(box.Right / scaleX) + 1, (int)Math.Ceiling(box.Bottom / scaleY) + 1);
        }

        var visited = new bool[mask.Length];
        var regions = ImmutableArray.CreateBuilder<VisualRegion>();
        for (var y = 0; y < sample.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            for (var x = 0; x < sample.Width; x++)
            {
                var index = y * sample.Width + x;
                if (visited[index] || mask[index] != 0) continue;
                if (!IsInteresting(color, sample, x, y, scaleX, scaleY)) 
                {
                    visited[index] = true;
                    continue;
                }

                var component = Flood(sample, mask, visited, x, y, color, scaleX, scaleY);
                if (component.Count < 24) continue;
                var bounds = BoundingBox.FromEdges(
                    component.MinX * scaleX,
                    component.MinY * scaleY,
                    (component.MaxX + 1) * scaleX,
                    (component.MaxY + 1) * scaleY);
                if (bounds.Area < 64) continue;
                var type = Classify(color, bounds, tokens, runtime, ct);
                regions.Add(new VisualRegion(type, bounds, type == ElementType.Picture ? 0.62 : 0.7));
            }
        }

        return regions.ToImmutable();
    }

    public static RuledLines DetectLines(Raster color, ExecutionRuntime runtime, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(color);
        ArgumentNullException.ThrowIfNull(runtime);
        ct.ThrowIfCancellationRequested();

        if (OpenCvBridge.Available)
        {
            try
            {
                return OpenCvAnalysis.DetectLines(color, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
            }
        }

        var gray = GrayPlane.FromRaster(color, runtime.Kernels, runtime, ct);
        var horizontal = new List<BoundingBox>();
        var vertical = new List<BoundingBox>();
        var minH = Math.Max(24, color.Width / 8);
        var minV = Math.Max(24, color.Height / 8);

        runtime.ForRows(color.Width, color.Height, ct, (start, end) =>
        {
            var local = new List<BoundingBox>();
            for (var y = start; y < end; y++)
            {
                var row = gray.Row(y);
                var x = 0;
                while (x < color.Width)
                {
                    while (x < color.Width && row[x] > 96) x++;
                    var startX = x;
                    while (x < color.Width && row[x] <= 96) x++;
                    if (x - startX >= minH)
                        local.Add(BoundingBox.FromEdges(startX, y, x, y + 1));
                }
            }
            if (local.Count == 0) return;
            lock (horizontal) horizontal.AddRange(local);
        });

        runtime.ForRows(color.Height, color.Width, ct, (start, end) =>
        {
            var local = new List<BoundingBox>();
            for (var x = start; x < end; x++)
            {
                var y = 0;
                while (y < color.Height)
                {
                    while (y < color.Height && gray.Row(y)[x] > 96) y++;
                    var startY = y;
                    while (y < color.Height && gray.Row(y)[x] <= 96) y++;
                    if (y - startY >= minV)
                        local.Add(BoundingBox.FromEdges(x, startY, x + 1, y));
                }
            }
            if (local.Count == 0) return;
            lock (vertical) vertical.AddRange(local);
        });

        return new RuledLines(MergeLines(horizontal, horizontal: true), MergeLines(vertical, horizontal: false));
    }

    public static double HandwritingScore(Raster color, BoundingBox lineBounds, IPixelKernels? kernels = null)
    {
        ArgumentNullException.ThrowIfNull(color);
        kernels ??= PixelKernels.Select();
        var left = Math.Clamp((int)Math.Floor(lineBounds.X), 0, color.Width - 1);
        var top = Math.Clamp((int)Math.Floor(lineBounds.Y), 0, color.Height - 1);
        var right = Math.Clamp((int)Math.Ceiling(lineBounds.Right), left + 1, color.Width);
        var bottom = Math.Clamp((int)Math.Ceiling(lineBounds.Bottom), top + 1, color.Height);
        var width = right - left;
        var height = bottom - top;
        if (width < 4 || height < 4) return 0;

        var ink = new bool[width * height];
        var colored = 0;
        var inkCount = 0;
        Span<byte> luminance = width <= 256 ? stackalloc byte[width] : new byte[width];
        for (var y = 0; y < height; y++)
        {
            var row = color.Row(top + y);
            kernels.Luminance(row.Slice(left * 4, width * 4), luminance);
            for (var x = 0; x < width; x++)
            {
                var i = (left + x) * 4;
                int b = row[i], g = row[i + 1], r = row[i + 2];
                var saturation = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
                if (luminance[x] < 160 || (saturation > 70 && luminance[x] < 210))
                {
                    ink[y * width + x] = true;
                    inkCount++;
                    if (saturation > 60) colored++;
                }
            }
        }
        if (inkCount < 8) return 0;

        var heights = new List<double>();
        var bottoms = new List<double>();
        var widths = new List<double>();
        var queue = new Queue<int>();
        for (var start = 0; start < ink.Length; start++)
        {
            if (!ink[start]) continue;
            ink[start] = false;
            queue.Enqueue(start);
            int minX = width, maxX = 0, minY = height, maxY = 0, count = 0;
            while (queue.Count > 0)
            {
                var index = queue.Dequeue();
                var x = index % width;
                var y = index / width;
                count++;
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                for (var dy = -1; dy <= 1; dy++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    var nx = x + dx;
                    var ny = y + dy;
                    if ((uint)nx >= (uint)width || (uint)ny >= (uint)height) continue;
                    var next = ny * width + nx;
                    if (!ink[next]) continue;
                    ink[next] = false;
                    queue.Enqueue(next);
                }
            }
            if (count >= 8)
            {
                heights.Add(maxY - minY + 1);
                bottoms.Add(maxY);
                widths.Add(maxX - minX + 1);
            }
        }
        if (heights.Count < 2) return 0;

        var meanHeight = Math.Max(1, heights.Average());
        var baselineMean = bottoms.Average();
        var baselineDeviation = Math.Sqrt(bottoms.Average(v => (v - baselineMean) * (v - baselineMean))) / meanHeight;
        var heightVariation = Coefficient(heights);
        var connected = widths.Count(w => w > meanHeight * 1.6) / (double)widths.Count;
        var colorRatio = colored / (double)inkCount;

        var score =
            Math.Clamp((baselineDeviation - 0.10) / 0.25, 0, 1) * 0.30
            + Math.Clamp((heightVariation - 0.25) / 0.45, 0, 1) * 0.20
            + connected * 0.25
            + colorRatio * 0.25;
        return Math.Clamp(score, 0, 1);
    }

    public static ChartInfo? AnalyzeChart(Raster color, BoundingBox region, ImmutableArray<RecognizedToken> tokens)
    {
        ArgumentNullException.ThrowIfNull(color);
        var cropBounds = Clamp(region, color);
        if (cropBounds.Width < 16 || cropBounds.Height < 16) return null;

        using var crop = color.Crop(cropBounds);
        var bars = DetectBars(crop);
        var pie = DetectPie(crop);
        var localTokens = tokens.Where(t => Overlaps(region, t.Bounds)).ToArray();
        var title = localTokens.OrderBy(t => t.Bounds.Y).FirstOrDefault()?.Text ?? "";
        var numeric = localTokens
            .Select(t => (Token: t, Value: ParseNumber(t.Text)))
            .Where(t => t.Value.HasValue)
            .ToArray();

        if (pie && bars.Count < 2)
        {
            return new ChartInfo
            {
                ChartType = "pie",
                Title = title,
                XAxis = EmptyAxis(),
                YAxis = EmptyAxis(),
                Legend = localTokens.Select(t => t.Text).Distinct().Take(8).ToArray(),
                Series =
                [
                    new ChartSeries
                    {
                        Name = title,
                        Points = localTokens.Select(t => Point(t, cropBounds)).ToArray()
                    }
                ]
            };
        }

        if (bars.Count >= 2)
        {
            var max = bars.Max(b => b.Height);
            var points = new ChartPoint[bars.Count];
            for (var i = 0; i < bars.Count; i++)
            {
                var bar = bars[i];
                var label = localTokens
                    .OrderBy(t => Math.Abs((t.Bounds.X + t.Bounds.Width / 2) - (cropBounds.X + bar.X + bar.Width / 2)))
                    .FirstOrDefault();
                var estimated = max <= 0 ? 0 : bar.Height / max;
                points[i] = new ChartPoint
                {
                    Category = label?.Text ?? $"c{i + 1}",
                    X = i,
                    Y = estimated,
                    Label = estimated.ToString("0.###"),
                    ValueKind = ChartValueKind.Estimated,
                    Confidence = 0.55,
                    Bounds = new BoundingBox
                    {
                        X = cropBounds.X + bar.X,
                        Y = cropBounds.Y + bar.Y,
                        Width = bar.Width,
                        Height = bar.Height
                    },
                    Provenance = NativeBlocks.Source("chart")
                };
            }

            return new ChartInfo
            {
                ChartType = "bar",
                Title = title,
                XAxis = new ChartAxis { Title = "", Unit = "", Minimum = 0, Maximum = bars.Count },
                YAxis = new ChartAxis { Title = "", Unit = "", Minimum = 0, Maximum = 1 },
                Legend = [],
                Series = [new ChartSeries { Name = title, Points = points }]
            };
        }

        if (numeric.Length >= 3)
        {
            return new ChartInfo
            {
                ChartType = "line",
                Title = title,
                XAxis = EmptyAxis(),
                YAxis = new ChartAxis
                {
                    Title = "",
                    Unit = "",
                    Minimum = numeric.Min(n => n.Value),
                    Maximum = numeric.Max(n => n.Value)
                },
                Legend = [],
                Series =
                [
                    new ChartSeries
                    {
                        Name = title,
                        Points = numeric.Select((n, i) => new ChartPoint
                        {
                            Category = n.Token.Text,
                            X = i,
                            Y = n.Value,
                            Label = n.Token.Text,
                            ValueKind = ChartValueKind.Exact,
                            Confidence = n.Token.Confidence,
                            Bounds = n.Token.Bounds,
                            Provenance = NativeBlocks.Source("chart")
                        }).ToArray()
                    }
                ]
            };
        }

        return null;
    }

    internal static ElementType ClassifyRegion(Raster color, BoundingBox bounds, ImmutableArray<RecognizedToken> tokens, ExecutionRuntime runtime, CancellationToken ct) =>
        Classify(color, bounds, tokens, runtime, ct);

    private static ElementType Classify(Raster color, BoundingBox bounds, ImmutableArray<RecognizedToken> tokens, ExecutionRuntime runtime, CancellationToken ct)
    {
        var chart = AnalyzeChart(color, bounds, tokens);
        if (chart is not null)
            return ElementType.Chart;
        using var crop = color.Crop(Clamp(bounds, color));
        var lines = DetectLines(crop, runtime, ct);
        foreach (var rule in Classifiers)
        {
            if (rule.Matches(crop, lines))
                return rule.Type;
        }
        return ElementType.Picture;
    }

    private readonly record struct Classifier(Func<Raster, RuledLines, bool> Matches, ElementType Type);

    private static readonly Classifier[] Classifiers =
    [
        new((crop, lines) => lines.Horizontal.Length >= 2 && lines.Vertical.Length >= 2, ElementType.Table),
        new((crop, _) => HasBoxes(crop), ElementType.Form),
        new((crop, _) => EdgeDensity(crop) > 0.18 && ColorSpread(crop) < 40, ElementType.Diagram)
    ];

    private static List<(int X, int Y, int Width, int Height)> DetectBars(Raster crop)
    {
        var bars = new List<(int X, int Y, int Width, int Height)>();
        var baseline = crop.Height - 2;
        var x = 0;
        while (x < crop.Width)
        {
            while (x < crop.Width && ColumnInk(crop, x) < crop.Height * 0.08) x++;
            var start = x;
            while (x < crop.Width && ColumnInk(crop, x) >= crop.Height * 0.08) x++;
            var width = x - start;
            if (width is >= 3 and <= 80)
            {
                var top = crop.Height;
                for (var xx = start; xx < x; xx++)
                    top = Math.Min(top, FirstInk(crop, xx));
                var height = baseline - top;
                if (height > crop.Height * 0.12)
                    bars.Add((start, top, width, height));
            }
        }
        return bars;
    }

    private static bool DetectPie(Raster crop)
    {
        var cx = crop.Width / 2.0;
        var cy = crop.Height / 2.0;
        var radius = Math.Min(cx, cy) * 0.7;
        var hits = 0;
        var samples = 36;
        for (var i = 0; i < samples; i++)
        {
            var angle = i * Math.PI * 2 / samples;
            var x = (int)Math.Clamp(cx + Math.Cos(angle) * radius, 0, crop.Width - 1);
            var y = (int)Math.Clamp(cy + Math.Sin(angle) * radius, 0, crop.Height - 1);
            var p = crop.Row(y);
            var lum = (p[x * 4] * 29 + p[x * 4 + 1] * 150 + p[x * 4 + 2] * 77) >> 8;
            if (lum < 200) hits++;
        }
        return hits >= samples * 0.7;
    }

    private static int ColumnInk(Raster crop, int x)
    {
        var ink = 0;
        for (var y = 0; y < crop.Height; y++)
        {
            var p = crop.Row(y);
            var lum = (p[x * 4] * 29 + p[x * 4 + 1] * 150 + p[x * 4 + 2] * 77) >> 8;
            if (lum < 150) ink++;
        }
        return ink;
    }

    private static int FirstInk(Raster crop, int x)
    {
        for (var y = 0; y < crop.Height; y++)
        {
            var p = crop.Row(y);
            var lum = (p[x * 4] * 29 + p[x * 4 + 1] * 150 + p[x * 4 + 2] * 77) >> 8;
            if (lum < 150) return y;
        }
        return crop.Height;
    }

    private static bool HasBoxes(Raster crop)
    {
        var edges = 0;
        for (var y = 1; y < crop.Height - 1; y += 2)
        {
            var row = crop.Row(y);
            for (var x = 1; x < crop.Width - 1; x += 2)
            {
                var i = x * 4;
                var lum = (row[i] * 29 + row[i + 1] * 150 + row[i + 2] * 77) >> 8;
                if (lum < 80) edges++;
            }
        }
        return edges > crop.Width * crop.Height / 80;
    }

    private static double EdgeDensity(Raster crop)
    {
        var edges = 0;
        var total = 0;
        for (var y = 1; y < crop.Height - 1; y += 2)
        {
            var prev = crop.Row(y - 1);
            var row = crop.Row(y);
            for (var x = 1; x < crop.Width - 1; x += 2)
            {
                var i = x * 4;
                var lum = (row[i] + row[i + 1] + row[i + 2]) / 3;
                var left = (row[i - 4] + row[i - 3] + row[i - 2]) / 3;
                var up = (prev[i] + prev[i + 1] + prev[i + 2]) / 3;
                if (Math.Abs(lum - left) + Math.Abs(lum - up) > 40) edges++;
                total++;
            }
        }
        return total == 0 ? 0 : edges / (double)total;
    }

    private static double ColorSpread(Raster crop)
    {
        long sum = 0, sumSq = 0;
        var n = 0;
        for (var y = 0; y < crop.Height; y += 3)
        {
            var row = crop.Row(y);
            for (var x = 0; x < crop.Width; x += 3)
            {
                var i = x * 4;
                var v = (row[i] + row[i + 1] + row[i + 2]) / 3;
                sum += v;
                sumSq += v * v;
                n++;
            }
        }
        if (n == 0) return 0;
        var mean = sum / (double)n;
        return Math.Sqrt(Math.Max(0, sumSq / (double)n - mean * mean));
    }

    private static bool IsInteresting(Raster color, GrayPlane sample, int x, int y, double scaleX, double scaleY)
    {
        var sx = Math.Clamp((int)(x * scaleX), 0, color.Width - 1);
        var sy = Math.Clamp((int)(y * scaleY), 0, color.Height - 1);
        var p = color.Row(sy);
        var i = sx * 4;
        var max = Math.Max(p[i], Math.Max(p[i + 1], p[i + 2]));
        var min = Math.Min(p[i], Math.Min(p[i + 1], p[i + 2]));
        var lum = sample.Row(y)[x];
        return max - min > 18 || lum < 210;
    }

    private sealed class Component
    {
        public int MinX = int.MaxValue, MinY = int.MaxValue, MaxX = 0, MaxY = 0, Count;
    }

    private static Component Flood(GrayPlane sample, byte[] mask, bool[] visited, int sx, int sy, Raster color, double scaleX, double scaleY)
    {
        var component = new Component();
        var stack = new Stack<(int X, int Y)>();
        stack.Push((sx, sy));
        visited[sy * sample.Width + sx] = true;
        while (stack.Count > 0)
        {
            var (x, y) = stack.Pop();
            component.Count++;
            component.MinX = Math.Min(component.MinX, x);
            component.MinY = Math.Min(component.MinY, y);
            component.MaxX = Math.Max(component.MaxX, x);
            component.MaxY = Math.Max(component.MaxY, y);
            for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++)
            {
                var nx = x + dx;
                var ny = y + dy;
                if ((uint)nx >= (uint)sample.Width || (uint)ny >= (uint)sample.Height) continue;
                var index = ny * sample.Width + nx;
                if (visited[index] || mask[index] != 0) continue;
                visited[index] = true;
                if (IsInteresting(color, sample, nx, ny, scaleX, scaleY))
                    stack.Push((nx, ny));
            }
        }
        return component;
    }

    private static void Fill(byte[] mask, int width, int height, int left, int top, int right, int bottom)
    {
        left = Math.Clamp(left, 0, width);
        right = Math.Clamp(right, 0, width);
        top = Math.Clamp(top, 0, height);
        bottom = Math.Clamp(bottom, 0, height);
        for (var y = top; y < bottom; y++)
            mask.AsSpan(y * width + left, Math.Max(0, right - left)).Fill(1);
    }

    private static ImmutableArray<BoundingBox> MergeLines(List<BoundingBox> lines, bool horizontal)
    {
        if (lines.Count == 0) return [];
        var ordered = horizontal
            ? lines.OrderBy(l => l.Y).ThenBy(l => l.X).ToList()
            : lines.OrderBy(l => l.X).ThenBy(l => l.Y).ToList();
        var merged = new List<BoundingBox>();
        var current = ordered[0];
        for (var i = 1; i < ordered.Count; i++)
        {
            var next = ordered[i];
            var close = horizontal
                ? next.Y <= current.Bottom + 2 && next.X <= current.Right + 3 && next.Right >= current.X - 3
                : next.X <= current.Right + 2 && next.Y <= current.Bottom + 3 && next.Bottom >= current.Y - 3;
            if (close) current = current.Union(next);
            else
            {
                merged.Add(current);
                current = next;
            }
        }
        merged.Add(current);
        return [.. merged];
    }

    private static BoundingBox Clamp(BoundingBox bounds, Raster image) =>
        BoundingBox.FromEdges(
            Math.Clamp(bounds.X, 0, image.Width - 1),
            Math.Clamp(bounds.Y, 0, image.Height - 1),
            Math.Clamp(bounds.Right, 1, image.Width),
            Math.Clamp(bounds.Bottom, 1, image.Height));

    private static bool Overlaps(BoundingBox a, BoundingBox b) => a.Intersection(b).Area > 0;

    private static ChartAxis EmptyAxis() => new() { Title = "", Unit = "", Minimum = null, Maximum = null };

    private static ChartPoint Point(RecognizedToken token, BoundingBox region) => new()
    {
        Category = token.Text,
        X = null,
        Y = ParseNumber(token.Text),
        Label = token.Text,
        ValueKind = ParseNumber(token.Text).HasValue ? ChartValueKind.Exact : ChartValueKind.Unknown,
        Confidence = token.Confidence,
        Bounds = token.Bounds,
        Provenance = NativeBlocks.Source("chart")
    };

    private static double? ParseNumber(string text)
    {
        var cleaned = new string(text.Where(ch => char.IsDigit(ch) || ch is '.' or '-' or ',').ToArray()).Replace(',', '.');
        return double.TryParse(cleaned, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static double Coefficient(List<double> values)
    {
        var mean = values.Average();
        if (Math.Abs(mean) < 1e-6) return 0;
        var variance = values.Sum(v => (v - mean) * (v - mean)) / values.Count;
        return Math.Sqrt(variance) / Math.Abs(mean);
    }
}
