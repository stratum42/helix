using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Imaging.Decoders;
using Helix.Adapters.Runtime;
using SkiaSharp;

namespace Helix.Adapters.Imaging;

public static class RasterCodec
{
    private static readonly Action<DetectedFormat, ReadOnlySpan<byte>, SecurityBudget>[] Validators =
    [
        (_, _, _) => throw new HelixException(HelixErrorKind.UnsupportedFormat, "Image format is not recognized."),
        (_, data, budget) => ValidateRaster(DetectedFormat.Jpeg, data, budget),
        (_, data, budget) => ValidateRaster(DetectedFormat.Png, data, budget),
        (_, data, budget) => TiffDecoder.Validate(data, budget),
        (_, data, budget) =>
        {
            var header = HeaderInspector.InspectSvg(data);
            budget.CheckImage(header.Width, header.Height);
        }
    ];

    public static Raster Decode(ReadOnlySpan<byte> data, SecurityBudget budget, ExecutionRuntime runtime, int depth = 0)
    {
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(runtime);
        runtime.Token.ThrowIfCancellationRequested();
        budget.CheckInput(data.Length);
        budget.CheckDepth(depth);

        var format = FormatSignatures.Detect(data);
        if (format == DetectedFormat.Unknown)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "Image format is not recognized.");

        Validators[(int)format](format, data, budget);
        Raster raster;
        try
        {
            raster = DecodeCore(data, format, budget, runtime, depth, runtime.Token);
        }
        catch (Exception ex) when (ex is not HelixException and not OperationCanceledException and not OutOfMemoryException)
        {
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Image could not be decoded safely.", ex);
        }
        if (format == DetectedFormat.Svg)
            budget.AddImage(raster.Width, raster.Height);
        return raster;
    }

    public static EncodedImage EncodePng(Raster image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return RasterBridge.Encode(image, SKEncodedImageFormat.Png, 100);
    }

    public static EncodedImage EncodeForVision(Raster image, VisionImageSettings settings, ExecutionRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(runtime);
        runtime.Token.ThrowIfCancellationRequested();

        var target = Fit(image.Width, image.Height, settings);
        Raster working = image;
        Raster? resized = null;
        try
        {
            if (target.Width != image.Width || target.Height != image.Height)
            {
                resized = Resize(image, target.Width, target.Height, runtime);
                working = resized;
            }

            var formatName = (settings.Format ?? "png").Trim().ToLowerInvariant();
            var format = formatName switch
            {
                "jpeg" or "jpg" => SKEncodedImageFormat.Jpeg,
                "webp" => SKEncodedImageFormat.Webp,
                _ => SKEncodedImageFormat.Png
            };
            var quality = Math.Clamp(settings.Quality, 1, 100);
            var floor = Math.Clamp(settings.QualityFloor, 1, quality);
            EncodedImage encoded;
            while (true)
            {
                encoded = RasterBridge.Encode(working, format, format == SKEncodedImageFormat.Png ? 100 : quality);
                if (!settings.MaxEncodedBytes.HasValue || encoded.Data.Length <= settings.MaxEncodedBytes.Value ||
                    format == SKEncodedImageFormat.Png || quality <= floor)
                    break;
                quality = Math.Max(floor, quality - 10);
            }

            if (settings.MaxEncodedBytes is int maxBytes && encoded.Data.Length > maxBytes)
                throw new HelixException(HelixErrorKind.VisionEndpointFailure,
                    $"Prepared vision image is {encoded.Data.Length} bytes, above the endpoint limit of {maxBytes}.");
            return encoded;
        }
        finally
        {
            resized?.Dispose();
        }
    }

    internal static Raster DecodeCore(
        ReadOnlySpan<byte> data,
        DetectedFormat format,
        SecurityBudget budget,
        ExecutionRuntime runtime,
        int depth,
        CancellationToken cancellationToken)
    {
        return format switch
        {
            DetectedFormat.Jpeg or DetectedFormat.Png =>
                JpegPngDecoder.Decode(data, format, runtime.Buffers, runtime.Kernels, runtime, cancellationToken),
            DetectedFormat.Tiff =>
                TiffDecoder.DecodePage(data.ToArray(), 0, runtime.Buffers, runtime.Kernels, runtime, cancellationToken),
            DetectedFormat.Svg =>
                SvgDecoder.DecodeAsImage(data, budget, runtime, depth, cancellationToken),
            _ => throw new HelixException(HelixErrorKind.UnsupportedFormat, "Image format is not recognized.")
        };
    }

    internal static Raster Resize(Raster source, int width, int height, ExecutionRuntime runtime)
    {
        var dest = source.Sibling(width, height, false);
        var xRatio = source.Width / (double)width;
        var yRatio = source.Height / (double)height;
        runtime.ForRows(width, height, runtime.Token, (start, end) =>
        {
            for (var y = start; y < end; y++)
            {
                var srcY = Math.Clamp((y + 0.5) * yRatio - 0.5, 0, source.Height - 1);
                var y0 = (int)Math.Floor(srcY);
                var y1 = Math.Min(source.Height - 1, y0 + 1);
                var fy = srcY - y0;
                var row = dest.Row(y);
                var top = source.Row(y0);
                var bottom = source.Row(y1);
                for (var x = 0; x < width; x++)
                {
                    var srcX = Math.Clamp((x + 0.5) * xRatio - 0.5, 0, source.Width - 1);
                    var x0 = (int)Math.Floor(srcX);
                    var x1 = Math.Min(source.Width - 1, x0 + 1);
                    var fx = srcX - x0;
                    var p00 = System.Runtime.Intrinsics.Vector128.Create(
                        (float)top[x0 * 4], top[x0 * 4 + 1], top[x0 * 4 + 2], top[x0 * 4 + 3]);
                    var p01 = System.Runtime.Intrinsics.Vector128.Create(
                        (float)top[x1 * 4], top[x1 * 4 + 1], top[x1 * 4 + 2], top[x1 * 4 + 3]);
                    var p10 = System.Runtime.Intrinsics.Vector128.Create(
                        (float)bottom[x0 * 4], bottom[x0 * 4 + 1], bottom[x0 * 4 + 2], bottom[x0 * 4 + 3]);
                    var p11 = System.Runtime.Intrinsics.Vector128.Create(
                        (float)bottom[x1 * 4], bottom[x1 * 4 + 1], bottom[x1 * 4 + 2], bottom[x1 * 4 + 3]);
                    var wx = System.Runtime.Intrinsics.Vector128.Create((float)fx);
                    var wy = System.Runtime.Intrinsics.Vector128.Create((float)fy);
                    var upper = p00 + (p01 - p00) * wx;
                    var lower = p10 + (p11 - p10) * wx;
                    var value = upper + (lower - upper) * wy + System.Runtime.Intrinsics.Vector128.Create(0.5f);
                    row[x * 4] = (byte)value[0];
                    row[x * 4 + 1] = (byte)value[1];
                    row[x * 4 + 2] = (byte)value[2];
                    row[x * 4 + 3] = (byte)value[3];
                }
            }
        });
        return dest;
    }

    private static void ValidateRaster(DetectedFormat format, ReadOnlySpan<byte> data, SecurityBudget budget)
    {
        var header = HeaderInspector.Inspect(format, data);
        budget.AddImage(header.Width, header.Height);
        budget.AddEntries();
    }

    private static (int Width, int Height) Fit(int width, int height, VisionImageSettings settings)
    {
        double scale = 1;
        if (settings.LongEdge is int edge && edge > 0)
            scale = Math.Min(scale, edge / (double)Math.Max(width, height));
        if (settings.MaxWidth is int maxW && maxW > 0)
            scale = Math.Min(scale, maxW / (double)width);
        if (settings.MaxHeight is int maxH && maxH > 0)
            scale = Math.Min(scale, maxH / (double)height);
        if (settings.MaxPixels is int maxPixels && maxPixels > 0 && width * (long)height > maxPixels)
            scale = Math.Min(scale, Math.Sqrt(maxPixels / (double)(width * (long)height)));
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }
}
