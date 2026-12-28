using Helix.Adapters.Contracts;
using Helix.Adapters.Runtime;

namespace Helix.Adapters.Imaging;

internal static class GeometryCorrection
{
    public static (Raster Image, Transform ToSource, string? Step) CorrectPerspective(
        Raster source, ExecutionRuntime runtime, CancellationToken cancellationToken)
    {
        if (OpenCvBridge.Available)
        {
            try
            {
                var corrected = OpenCvAnalysis.CorrectPerspective(source);
                return (corrected.Image, corrected.ToSource, corrected.Step is null ? "opencv" : corrected.Step + ",opencv");
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
            }
        }

        var gray = GrayPlane.FromRaster(source, runtime.Kernels, runtime, cancellationToken);
        var sample = gray.Downsample(720, runtime, cancellationToken);
        if (!TryFindQuad(sample, out var quad))
            return (source, Transform.Identity, null);

        var scaleX = source.Width / (double)sample.Width;
        var scaleY = source.Height / (double)sample.Height;
        for (var i = 0; i < 4; i++)
            quad[i] = (quad[i].X * scaleX, quad[i].Y * scaleY);

        var width = Math.Max(Distance(quad[0], quad[1]), Distance(quad[3], quad[2]));
        var height = Math.Max(Distance(quad[0], quad[3]), Distance(quad[1], quad[2]));
        var destW = Math.Max(32, (int)Math.Round(width));
        var destH = Math.Max(32, (int)Math.Round(height));
        if (destW * (long)destH > (long)source.Width * source.Height * 2)
            return (source, Transform.Identity, null);

        var destToSource = Homography(
            [(0, 0), (destW, 0), (destW, destH), (0, destH)],
            quad);
        var warped = PixelMath.Warp(source, destW, destH, destToSource, runtime, cancellationToken);
        return (warped, destToSource, "perspective");
    }

    public static (Raster Image, Transform ToSource, string? Step) Deskew(
        Raster source, ExecutionRuntime runtime, CancellationToken cancellationToken)
    {
        if (OpenCvBridge.Available)
        {
            try
            {
                var deskewed = OpenCvAnalysis.Deskew(source);
                return (deskewed.Image, deskewed.ToSource, deskewed.Step is null ? "opencv" : deskewed.Step + ",opencv");
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
            }
        }

        var gray = GrayPlane.FromRaster(source, runtime.Kernels, runtime, cancellationToken).Downsample(640, runtime, cancellationToken);
        var bestAngle = 0.0;
        var bestScore = double.MinValue;
        for (var angle = -12.0; angle <= 12.0; angle += 0.5)
        {
            var score = SkewScore(gray, angle);
            if (score > bestScore)
            {
                bestScore = score;
                bestAngle = angle;
            }
        }

        if (Math.Abs(bestAngle) < 0.4)
            return (source, Transform.Identity, null);

        var radians = -bestAngle * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var width = Math.Max(1, (int)Math.Ceiling(source.Width * Math.Abs(cos) + source.Height * Math.Abs(sin)));
        var height = Math.Max(1, (int)Math.Ceiling(source.Width * Math.Abs(sin) + source.Height * Math.Abs(cos)));
        var cx = source.Width / 2.0;
        var cy = source.Height / 2.0;
        var dx = width / 2.0;
        var dy = height / 2.0;
        var toDest = Transform.Translation(-cx, -cy)
            .Then(new Transform(cos, -sin, 0, sin, cos, 0, 0, 0, 1))
            .Then(Transform.Translation(dx, dy));
        var warped = PixelMath.Warp(source, width, height, toDest.Inverse(), runtime, cancellationToken);
        return (warped, toDest.Inverse(), "deskew");
    }

    private static bool TryFindQuad(GrayPlane gray, out (double X, double Y)[] quad)
    {
        quad = [];
        var border = BorderMedian(gray);
        var mask = new bool[gray.Width * gray.Height];
        var foreground = 0;
        for (var y = 0; y < gray.Height; y++)
        {
            var row = gray.Row(y);
            for (var x = 0; x < gray.Width; x++)
            {
                var on = Math.Abs(row[x] - border) > 28;
                mask[y * gray.Width + x] = on;
                if (on) foreground++;
            }
        }

        if (foreground < gray.Width * gray.Height * 0.2)
            return false;

        var minSum = double.MaxValue;
        var maxSum = double.MinValue;
        var minDiff = double.MaxValue;
        var maxDiff = double.MinValue;
        (double X, double Y) tl = default, tr = default, br = default, bl = default;
        for (var y = 1; y < gray.Height - 1; y++)
        {
            for (var x = 1; x < gray.Width - 1; x++)
            {
                if (!mask[y * gray.Width + x]) continue;
                var sum = x + y;
                var diff = x - y;
                if (sum < minSum) { minSum = sum; tl = (x, y); }
                if (sum > maxSum) { maxSum = sum; br = (x, y); }
                if (diff > maxDiff) { maxDiff = diff; tr = (x, y); }
                if (diff < minDiff) { minDiff = diff; bl = (x, y); }
            }
        }

        quad = [tl, tr, br, bl];
        var area = QuadArea(quad);
        var imageArea = gray.Width * (double)gray.Height;
        if (area < imageArea * 0.25 || area > imageArea * 0.98)
            return false;
        if (Distance(tl, tr) < 16 || Distance(tl, bl) < 16)
            return false;
        var inset = Math.Min(Math.Min(tl.X, tl.Y), Math.Min(gray.Width - br.X, gray.Height - br.Y));
        return inset > 2 || area < imageArea * 0.92;
    }

    private static byte BorderMedian(GrayPlane gray)
    {
        var samples = new List<byte>(gray.Width * 2 + gray.Height * 2);
        for (var x = 0; x < gray.Width; x++)
        {
            samples.Add(gray.Row(0)[x]);
            samples.Add(gray.Row(gray.Height - 1)[x]);
        }
        for (var y = 0; y < gray.Height; y++)
        {
            samples.Add(gray.Row(y)[0]);
            samples.Add(gray.Row(y)[gray.Width - 1]);
        }
        samples.Sort();
        return samples[samples.Count / 2];
    }

    private static double SkewScore(GrayPlane gray, double angle)
    {
        var radians = angle * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var rows = new double[gray.Height];
        for (var y = 0; y < gray.Height; y++)
        {
            var dark = 0;
            for (var x = 0; x < gray.Width; x += 2)
            {
                var sx = (int)Math.Round(cos * x + sin * y);
                var sy = (int)Math.Round(-sin * x + cos * y);
                if ((uint)sx < (uint)gray.Width && (uint)sy < (uint)gray.Height && gray.Row(sy)[sx] < 140)
                    dark++;
            }
            rows[y] = dark;
        }
        return Variance(rows);
    }

    private static Transform Homography((double X, double Y)[] from, (double X, double Y)[] to)
    {
        var a = new double[8, 9];
        for (var i = 0; i < 4; i++)
        {
            var (x, y) = from[i];
            var (u, v) = to[i];
            a[i * 2, 0] = x; a[i * 2, 1] = y; a[i * 2, 2] = 1;
            a[i * 2, 6] = -u * x; a[i * 2, 7] = -u * y; a[i * 2, 8] = u;
            a[i * 2 + 1, 3] = x; a[i * 2 + 1, 4] = y; a[i * 2 + 1, 5] = 1;
            a[i * 2 + 1, 6] = -v * x; a[i * 2 + 1, 7] = -v * y; a[i * 2 + 1, 8] = v;
        }

        for (var col = 0; col < 8; col++)
        {
            var pivot = col;
            for (var row = col + 1; row < 8; row++)
                if (Math.Abs(a[row, col]) > Math.Abs(a[pivot, col])) pivot = row;
            if (Math.Abs(a[pivot, col]) < 1e-12)
                throw new HelixException(HelixErrorKind.InternalFailure, "Perspective transform could not be solved.");
            if (pivot != col)
            {
                for (var k = col; k < 9; k++)
                    (a[col, k], a[pivot, k]) = (a[pivot, k], a[col, k]);
            }
            var diag = a[col, col];
            for (var k = col; k < 9; k++) a[col, k] /= diag;
            for (var row = 0; row < 8; row++)
            {
                if (row == col) continue;
                var factor = a[row, col];
                for (var k = col; k < 9; k++)
                    a[row, k] -= factor * a[col, k];
            }
        }

        return new Transform(a[0, 8], a[1, 8], a[2, 8], a[3, 8], a[4, 8], a[5, 8], a[6, 8], a[7, 8], 1);
    }

    private static double Distance((double X, double Y) a, (double X, double Y) b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double QuadArea((double X, double Y)[] q) =>
        0.5 * Math.Abs(q[0].X * q[1].Y + q[1].X * q[2].Y + q[2].X * q[3].Y + q[3].X * q[0].Y
            - (q[0].Y * q[1].X + q[1].Y * q[2].X + q[2].Y * q[3].X + q[3].Y * q[0].X));

    private static double Variance(double[] values)
    {
        var mean = values.Average();
        return values.Sum(v => (v - mean) * (v - mean));
    }
}
