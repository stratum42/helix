using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Runtime;
using SkiaSharp;

namespace Helix.Adapters.Imaging.Decoders;

internal static class RasterBridge
{
    public static Raster FromBitmap(SKBitmap bitmap, BufferPool pool, IPixelKernels kernels, ExecutionRuntime runtime, CancellationToken cancellationToken)
    {
        SKBitmap? converted = null;
        var source = bitmap;
        if (bitmap.ColorType != SKColorType.Bgra8888)
        {
            converted = bitmap.Copy(SKColorType.Bgra8888)
                ?? throw new HelixException(HelixErrorKind.InternalFailure, "Bitmap conversion to BGRA failed.");
            source = converted;
        }

        var raster = Raster.Create(pool, source.Width, source.Height, false);
        try
        {
            CopyFromBitmap(source, raster);
            Composite(raster, kernels, runtime, cancellationToken);
            return raster;
        }
        catch
        {
            raster.Dispose();
            throw;
        }
        finally
        {
            converted?.Dispose();
        }
    }

    public static SKBitmap ToBitmap(Raster raster)
    {
        var info = new SKImageInfo(raster.Width, raster.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        var bitmap = new SKBitmap(info);
        CopyToBitmap(raster, bitmap);
        return bitmap;
    }

    public static unsafe void CopyFromBitmap(SKBitmap bitmap, Raster raster)
    {
        var src = (byte*)bitmap.GetPixels();
        if (src is null)
            throw new HelixException(HelixErrorKind.InternalFailure, "Bitmap pixels are unavailable.");
        var stride = bitmap.RowBytes;
        for (var y = 0; y < raster.Height; y++)
            new Span<byte>(src + y * stride, raster.Stride).CopyTo(raster.Row(y));
    }

    public static unsafe void CopyToBitmap(Raster raster, SKBitmap bitmap)
    {
        var dst = (byte*)bitmap.GetPixels();
        if (dst is null)
            throw new HelixException(HelixErrorKind.InternalFailure, "Bitmap pixels are unavailable.");
        var stride = bitmap.RowBytes;
        for (var y = 0; y < raster.Height; y++)
            raster.Row(y).CopyTo(new Span<byte>(dst + y * stride, raster.Stride));
    }

    public static void Composite(Raster raster, IPixelKernels kernels, ExecutionRuntime runtime, CancellationToken cancellationToken)
    {
        runtime.ForRows(raster.Width, raster.Height, cancellationToken, (start, end) =>
        {
            for (var y = start; y < end; y++)
                kernels.CompositeOnWhite(raster.Row(y));
        });
    }

    public static EncodedImage Encode(Raster raster, SKEncodedImageFormat format, int quality)
    {
        using var bitmap = ToBitmap(raster);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, quality)
            ?? throw new HelixException(HelixErrorKind.InternalFailure, "Image encoding failed.");
        var media = format switch
        {
            SKEncodedImageFormat.Jpeg => "image/jpeg",
            SKEncodedImageFormat.Webp => "image/webp",
            _ => "image/png"
        };
        return new EncodedImage(data.ToArray(), media, raster.Width, raster.Height);
    }
}
