using SkiaSharp;

namespace Helix.Adapters.Imaging;

public static class ImageCodec
{
    public static RasterImage Decode(byte[] bytes, int pageNumber)
    {
        using var decoded = SKBitmap.Decode(bytes) ?? throw new AdapterException(AdapterFailureKind.UnsupportedFormat, "Page image could not be decoded.");
        using var bgra = decoded.ColorType == SKColorType.Bgra8888 ? decoded.Copy() : decoded.Copy(SKColorType.Bgra8888);
        if (bgra is null)
        {
            throw new AdapterException(AdapterFailureKind.Internal, "Page image could not be converted to BGRA.");
        }

        var stride = bgra.RowBytes;
        var pixels = new byte[stride * bgra.Height];
        System.Runtime.InteropServices.Marshal.Copy(bgra.GetPixels(), pixels, 0, pixels.Length);
        return new RasterImage
        {
            PageNumber = pageNumber,
            Width = bgra.Width,
            Height = bgra.Height,
            Bgra = pixels,
            Stride = stride
        };
    }

    public static SKBitmap ToBitmap(RasterImage image)
    {
        var bitmap = new SKBitmap(image.Width, image.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        System.Runtime.InteropServices.Marshal.Copy(image.Bgra, 0, bitmap.GetPixels(), image.Bgra.Length);
        return bitmap;
    }

    public static RasterImage FromBitmap(SKBitmap bitmap, int pageNumber, IEnumerable<string>? steps = null)
    {
        using var bgra = bitmap.ColorType == SKColorType.Bgra8888 ? bitmap.Copy() : bitmap.Copy(SKColorType.Bgra8888);
        if (bgra is null)
        {
            throw new AdapterException(AdapterFailureKind.Internal, "Bitmap conversion failed.");
        }
        var stride = bgra.RowBytes;
        var pixels = new byte[stride * bgra.Height];
        System.Runtime.InteropServices.Marshal.Copy(bgra.GetPixels(), pixels, 0, pixels.Length);
        return new RasterImage
        {
            PageNumber = pageNumber,
            Width = bgra.Width,
            Height = bgra.Height,
            Bgra = pixels,
            Stride = stride,
            Preprocessing = steps?.ToList() ?? []
        };
    }
}
