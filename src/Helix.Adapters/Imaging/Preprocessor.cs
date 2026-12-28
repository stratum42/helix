using SkiaSharp;

namespace Helix.Adapters.Imaging;

public static class Preprocessor
{
    public static RasterImage PrepareForOcr(RasterImage source)
    {
        using var bitmap = ImageCodec.ToBitmap(source);
        var steps = new List<string>(source.Preprocessing);
        var angle = EstimateSkewDegrees(bitmap);
        SKBitmap working = bitmap;
        SKBitmap? rotated = null;
        if (Math.Abs(angle) >= 0.4 && Math.Abs(angle) <= 15)
        {
            rotated = Rotate(bitmap, -angle);
            working = rotated;
            steps.Add("deskew");
        }

        using var contrasted = AdjustContrast(working);
        steps.Add("contrast");
        using var denoised = Denoise(contrasted);
        steps.Add("denoise");
        var result = ImageCodec.FromBitmap(denoised, source.PageNumber, steps);
        rotated?.Dispose();
        return result;
    }

    public static PreparedImage PrepareForVision(RasterImage source, VisionEndpointSettings settings)
    {
        using var bitmap = ImageCodec.ToBitmap(source);
        var target = Fit(bitmap.Width, bitmap.Height, settings);
        SKBitmap scaled = bitmap;
        SKBitmap? resized = null;
        if (target.width != bitmap.Width || target.height != bitmap.Height)
        {
            resized = bitmap.Resize(new SKImageInfo(target.width, target.height), SKSamplingOptions.Default);
            if (resized is null)
            {
                throw new AdapterException(AdapterFailureKind.VisionEndpoint, "Vision image resize failed.");
            }
            scaled = resized;
        }

        var format = (settings.Format ?? "png").Trim().ToLowerInvariant();
        var encodedFormat = format switch
        {
            "jpeg" or "jpg" => SKEncodedImageFormat.Jpeg,
            "webp" => SKEncodedImageFormat.Webp,
            _ => SKEncodedImageFormat.Png
        };
        var media = encodedFormat switch
        {
            SKEncodedImageFormat.Jpeg => "image/jpeg",
            SKEncodedImageFormat.Webp => "image/webp",
            _ => "image/png"
        };

        var quality = Math.Clamp(settings.Quality, 1, 100);
        var floor = Math.Clamp(settings.QualityFloor, 1, quality);
        byte[]? encoded = null;
        while (true)
        {
            using var image = SKImage.FromBitmap(scaled);
            using var data = image.Encode(encodedFormat, encodedFormat == SKEncodedImageFormat.Png ? 100 : quality);
            encoded = data.ToArray();
            if (settings.MaxEncodedBytes is null || encoded.Length <= settings.MaxEncodedBytes || encodedFormat == SKEncodedImageFormat.Png || quality <= floor)
            {
                break;
            }
            quality = Math.Max(floor, quality - 10);
        }

        if (settings.MaxEncodedBytes is int maxBytes && encoded!.Length > maxBytes)
        {
            resized?.Dispose();
            throw new AdapterException(AdapterFailureKind.VisionEndpoint,
                $"Prepared vision image is {encoded.Length} bytes, above the endpoint limit of {maxBytes}.");
        }

        var prepared = new PreparedImage
        {
            Bytes = encoded!,
            MediaType = media,
            Width = scaled.Width,
            Height = scaled.Height,
            ScaleX = source.Width / (double)scaled.Width,
            ScaleY = source.Height / (double)scaled.Height
        };
        resized?.Dispose();
        return prepared;
    }

    private static (int width, int height) Fit(int width, int height, VisionEndpointSettings settings)
    {
        double scale = 1;
        if (settings.LongEdge is int edge && edge > 0)
        {
            scale = Math.Min(scale, edge / (double)Math.Max(width, height));
        }
        if (settings.MaxWidth is int maxW && maxW > 0)
        {
            scale = Math.Min(scale, maxW / (double)width);
        }
        if (settings.MaxHeight is int maxH && maxH > 0)
        {
            scale = Math.Min(scale, maxH / (double)height);
        }
        if (settings.MaxPixels is int maxPixels && maxPixels > 0 && width * (long)height > maxPixels)
        {
            scale = Math.Min(scale, Math.Sqrt(maxPixels / (double)(width * (long)height)));
        }

        var w = Math.Max(1, (int)Math.Round(width * scale));
        var h = Math.Max(1, (int)Math.Round(height * scale));
        return (w, h);
    }

    private static double EstimateSkewDegrees(SKBitmap bitmap)
    {
        var bestAngle = 0.0;
        var bestScore = double.MinValue;
        for (var angle = -8.0; angle <= 8.0; angle += 0.5)
        {
            using var rotated = Math.Abs(angle) < 0.01 ? bitmap.Copy() : Rotate(bitmap, angle);
            var score = HorizontalProjectionVariance(rotated);
            if (score > bestScore)
            {
                bestScore = score;
                bestAngle = angle;
            }
        }
        return bestAngle;
    }

    private static double HorizontalProjectionVariance(SKBitmap bitmap)
    {
        var rows = new double[bitmap.Height];
        for (var y = 0; y < bitmap.Height; y++)
        {
            var dark = 0;
            for (var x = 0; x < bitmap.Width; x += 2)
            {
                var c = bitmap.GetPixel(x, y);
                if (c.Red + c.Green + c.Blue < 380)
                {
                    dark++;
                }
            }
            rows[y] = dark;
        }
        var mean = rows.Average();
        return rows.Sum(v => (v - mean) * (v - mean));
    }

    private static SKBitmap Rotate(SKBitmap source, double degrees)
    {
        var radians = degrees * Math.PI / 180.0;
        var sin = Math.Abs(Math.Sin(radians));
        var cos = Math.Abs(Math.Cos(radians));
        var width = (int)Math.Ceiling(source.Width * cos + source.Height * sin);
        var height = (int)Math.Ceiling(source.Width * sin + source.Height * cos);
        var rotated = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(rotated);
        canvas.Clear(SKColors.White);
        canvas.Translate(width / 2f, height / 2f);
        canvas.RotateDegrees((float)degrees);
        canvas.Translate(-source.Width / 2f, -source.Height / 2f);
        canvas.DrawBitmap(source, 0, 0, SKSamplingOptions.Default);
        return rotated;
    }

    private static SKBitmap AdjustContrast(SKBitmap source)
    {
        var output = new SKBitmap(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        byte min = 255, max = 0;
        for (var y = 0; y < source.Height; y += 2)
        {
            for (var x = 0; x < source.Width; x += 2)
            {
                var c = source.GetPixel(x, y);
                var g = (byte)((c.Red + c.Green + c.Blue) / 3);
                if (g < min) min = g;
                if (g > max) max = g;
            }
        }
        var range = Math.Max(1, max - min);
        for (var y = 0; y < source.Height; y++)
        {
            for (var x = 0; x < source.Width; x++)
            {
                var c = source.GetPixel(x, y);
                byte Stretch(byte v) => (byte)Math.Clamp((v - min) * 255 / range, 0, 255);
                output.SetPixel(x, y, new SKColor(Stretch(c.Red), Stretch(c.Green), Stretch(c.Blue), c.Alpha));
            }
        }
        return output;
    }

    private static SKBitmap Denoise(SKBitmap source)
    {
        var output = new SKBitmap(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        for (var y = 0; y < source.Height; y++)
        {
            for (var x = 0; x < source.Width; x++)
            {
                var samples = new List<byte>(9);
                for (var dy = -1; dy <= 1; dy++)
                {
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        var xx = Math.Clamp(x + dx, 0, source.Width - 1);
                        var yy = Math.Clamp(y + dy, 0, source.Height - 1);
                        var c = source.GetPixel(xx, yy);
                        samples.Add((byte)((c.Red + c.Green + c.Blue) / 3));
                    }
                }
                samples.Sort();
                var m = samples[samples.Count / 2];
                output.SetPixel(x, y, new SKColor(m, m, m));
            }
        }
        return output;
    }
}
