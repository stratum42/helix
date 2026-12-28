using System.Collections.Immutable;
using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Runtime;
using OpenCvSharp;

namespace Helix.Adapters.Imaging;

internal static class OpenCvAnalysis
{
    public static (Raster Image, Transform ToSource, string? Step) CorrectPerspective(Raster source)
    {
        using var gray = OpenCvBridge.Gray(source);
        using var sample = new Mat();
        var scale = Math.Min(1.0, 720.0 / Math.Max(gray.Width, gray.Height));
        Cv2.Resize(gray, sample, new Size(Math.Max(1, (int)Math.Round(gray.Width * scale)), Math.Max(1, (int)Math.Round(gray.Height * scale))));
        using var edges = new Mat();
        Cv2.Canny(sample, edges, 60, 180);
        Cv2.FindContours(edges, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        Point[]? best = null;
        var bestArea = 0.0;
        foreach (var contour in contours)
        {
            var peri = Cv2.ArcLength(contour, true);
            var approx = Cv2.ApproxPolyDP(contour, 0.02 * peri, true);
            if (approx.Length != 4)
                continue;
            var area = Math.Abs(Cv2.ContourArea(approx));
            if (area > bestArea)
            {
                bestArea = area;
                best = approx;
            }
        }

        if (best is null || bestArea < sample.Width * sample.Height * 0.25)
            return (source, Transform.Identity, null);

        var ordered = Order(best.Select(p => (X: p.X / scale, Y: p.Y / scale)).ToArray());
        var width = Math.Max(Distance(ordered[0], ordered[1]), Distance(ordered[3], ordered[2]));
        var height = Math.Max(Distance(ordered[0], ordered[3]), Distance(ordered[1], ordered[2]));
        var destW = Math.Max(32, (int)Math.Round(width));
        var destH = Math.Max(32, (int)Math.Round(height));
        if (destW * (long)destH > (long)source.Width * source.Height * 2)
            return (source, Transform.Identity, null);

        var src = ordered.Select(p => new Point2f((float)p.X, (float)p.Y)).ToArray();
        var dst = new[] { new Point2f(0, 0), new Point2f(destW, 0), new Point2f(destW, destH), new Point2f(0, destH) };
        using var matrix = Cv2.GetPerspectiveTransform(src, dst);
        using var bgra = OpenCvBridge.Bgra(source);
        using var warped = new Mat();
        Cv2.WarpPerspective(bgra, warped, matrix, new Size(destW, destH));
        using var inverse = Cv2.GetPerspectiveTransform(dst, src);
        return (OpenCvBridge.ToRaster(warped, source), ToTransform(inverse), "perspective");
    }

    public static (Raster Image, Transform ToSource, string? Step) Deskew(Raster source)
    {
        using var gray = OpenCvBridge.Gray(source);
        using var sample = new Mat();
        var scale = Math.Min(1.0, 640.0 / Math.Max(gray.Width, gray.Height));
        Cv2.Resize(gray, sample, new Size(Math.Max(1, (int)Math.Round(gray.Width * scale)), Math.Max(1, (int)Math.Round(gray.Height * scale))));
        using var edges = new Mat();
        Cv2.Canny(sample, edges, 50, 150);
        var lines = Cv2.HoughLinesP(edges, 1, Math.PI / 180.0, 60, 40, 12);
        if (lines.Length == 0)
            return (source, Transform.Identity, null);

        var angles = lines
            .Select(line => Math.Atan2(line.P2.Y - line.P1.Y, line.P2.X - line.P1.X) * 180.0 / Math.PI)
            .Where(angle => Math.Abs(angle) <= 12.0)
            .OrderBy(angle => angle)
            .ToArray();
        if (angles.Length == 0)
            return (source, Transform.Identity, null);
        var angle = angles[angles.Length / 2];
        if (Math.Abs(angle) < 0.4)
            return (source, Transform.Identity, null);

        var center = new Point2f(source.Width / 2f, source.Height / 2f);
        using var matrix = Cv2.GetRotationMatrix2D(center, angle, 1.0);
        var cos = Math.Abs(matrix.At<double>(0, 0));
        var sin = Math.Abs(matrix.At<double>(0, 1));
        var width = Math.Max(1, (int)Math.Ceiling(source.Width * cos + source.Height * sin));
        var height = Math.Max(1, (int)Math.Ceiling(source.Width * sin + source.Height * cos));
        matrix.Set(0, 2, matrix.At<double>(0, 2) + width / 2.0 - center.X);
        matrix.Set(1, 2, matrix.At<double>(1, 2) + height / 2.0 - center.Y);
        using var bgra = OpenCvBridge.Bgra(source);
        using var rotated = new Mat();
        Cv2.WarpAffine(bgra, rotated, matrix, new Size(width, height), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.White);
        using var inverse = new Mat();
        Cv2.InvertAffineTransform(matrix, inverse);
        return (OpenCvBridge.ToRaster(rotated, source), Affine(inverse), "deskew");
    }

    public static Raster Enhance(Raster color, ImageProfile profile, List<string> steps, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var gray = OpenCvBridge.Gray(color);
        steps.Add("opencv");
        if (profile == ImageProfile.Photo)
        {
            using var denoised = new Mat();
            Cv2.MedianBlur(gray, denoised, 3);
            steps.Add("denoise");
            using var clahe = Cv2.CreateCLAHE(2.0, new Size(8, 8));
            using var equalized = new Mat();
            clahe.Apply(denoised, equalized);
            steps.Add("clahe");
            using var background = new Mat();
            var radius = Math.Max(8, Math.Min(gray.Width, gray.Height) / 30) | 1;
            Cv2.GaussianBlur(equalized, background, new Size(radius, radius), 0);
            using var normalized = new Mat();
            Cv2.Divide(equalized, background, normalized, 255);
            steps.Add("illumination");
            Finish(normalized, steps);
            return OpenCvBridge.GrayToRaster(normalized, color);
        }

        using var screenshot = new Mat();
        using var local = Cv2.CreateCLAHE(2.0, new Size(8, 8));
        local.Apply(gray, screenshot);
        steps.Add("clahe");
        Finish(screenshot, steps);
        return OpenCvBridge.GrayToRaster(screenshot, color);
    }

    public static RuledLines DetectLines(Raster color, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var gray = OpenCvBridge.Gray(color);
        using var binary = new Mat();
        Cv2.Threshold(gray, binary, 0, 255, ThresholdTypes.BinaryInv | ThresholdTypes.Otsu);
        var horizontal = ExtractLines(binary, horizontal: true);
        var vertical = ExtractLines(binary, horizontal: false);
        return new RuledLines([.. horizontal], [.. vertical]);
    }

    public static ImmutableArray<VisualRegion> DetectRegions(Raster color, ImmutableArray<RecognizedToken> tokens, ExecutionRuntime runtime, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var gray = OpenCvBridge.Gray(color);
        using var sample = new Mat();
        var scale = Math.Min(1.0, 480.0 / Math.Max(gray.Width, gray.Height));
        var width = Math.Max(1, (int)Math.Round(gray.Width * scale));
        var height = Math.Max(1, (int)Math.Round(gray.Height * scale));
        Cv2.Resize(gray, sample, new Size(width, height));
        using var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        foreach (var token in tokens)
        {
            var box = token.Bounds;
            var x1 = Math.Clamp((int)(box.X * scale) - 1, 0, width - 1);
            var y1 = Math.Clamp((int)(box.Y * scale) - 1, 0, height - 1);
            var x2 = Math.Clamp((int)Math.Ceiling(box.Right * scale) + 1, x1 + 1, width);
            var y2 = Math.Clamp((int)Math.Ceiling(box.Bottom * scale) + 1, y1 + 1, height);
            Cv2.Rectangle(mask, new Rect(x1, y1, x2 - x1, y2 - y1), Scalar.All(255), -1);
        }

        using var edges = new Mat();
        Cv2.Canny(sample, edges, 40, 120);
        Cv2.BitwiseAnd(edges, ~mask, edges);
        Cv2.FindContours(edges, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var regions = ImmutableArray.CreateBuilder<VisualRegion>();
        var scaleX = color.Width / (double)width;
        var scaleY = color.Height / (double)height;
        foreach (var contour in contours)
        {
            var rect = Cv2.BoundingRect(contour);
            if (rect.Width * rect.Height < 24)
                continue;
            var bounds = BoundingBox.FromEdges(rect.X * scaleX, rect.Y * scaleY, (rect.X + rect.Width) * scaleX, (rect.Y + rect.Height) * scaleY);
            if (bounds.Area < 64)
                continue;
            var type = VisualAnalysis.ClassifyRegion(color, bounds, tokens, runtime, ct);
            regions.Add(new VisualRegion(type, bounds, type == ElementType.Picture ? 0.62 : 0.7));
        }
        return regions.ToImmutable();
    }

    private static List<BoundingBox> ExtractLines(Mat binary, bool horizontal)
    {
        var length = horizontal ? Math.Max(24, binary.Width / 8) : Math.Max(24, binary.Height / 8);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, horizontal ? new Size(length, 1) : new Size(1, length));
        using var opened = new Mat();
        Cv2.MorphologyEx(binary, opened, MorphTypes.Open, kernel);
        Cv2.FindContours(opened, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var lines = new List<BoundingBox>();
        foreach (var contour in contours)
        {
            var rect = Cv2.BoundingRect(contour);
            if (horizontal && rect.Width >= length)
                lines.Add(BoundingBox.FromEdges(rect.X, rect.Y, rect.X + rect.Width, rect.Y + Math.Max(1, rect.Height)));
            else if (!horizontal && rect.Height >= length)
                lines.Add(BoundingBox.FromEdges(rect.X, rect.Y, rect.X + Math.Max(1, rect.Width), rect.Y + rect.Height));
        }
        return lines;
    }

    private static void Finish(Mat gray, List<string> steps)
    {
        if (Cv2.Mean(gray).Val0 < 110)
        {
            Cv2.BitwiseNot(gray, gray);
            steps.Add("invert");
        }
        Cv2.Normalize(gray, gray, 0, 255, NormTypes.MinMax);
        steps.Add("contrast");
    }

    private static (double X, double Y)[] Order((double X, double Y)[] points)
    {
        var sum = points.OrderBy(p => p.X + p.Y).ToArray();
        var diff = points.OrderBy(p => p.X - p.Y).ToArray();
        return [sum[0], diff[^1], sum[^1], diff[0]];
    }

    private static Transform ToTransform(Mat matrix) =>
        new(
            matrix.At<double>(0, 0), matrix.At<double>(0, 1), matrix.At<double>(0, 2),
            matrix.At<double>(1, 0), matrix.At<double>(1, 1), matrix.At<double>(1, 2),
            matrix.At<double>(2, 0), matrix.At<double>(2, 1), matrix.At<double>(2, 2));

    private static Transform Affine(Mat matrix) =>
        new(
            matrix.At<double>(0, 0), matrix.At<double>(0, 1), matrix.At<double>(0, 2),
            matrix.At<double>(1, 0), matrix.At<double>(1, 1), matrix.At<double>(1, 2),
            0, 0, 1);

    private static double Distance((double X, double Y) a, (double X, double Y) b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
