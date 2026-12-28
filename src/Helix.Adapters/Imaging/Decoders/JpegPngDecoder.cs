using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Runtime;
using SkiaSharp;

namespace Helix.Adapters.Imaging.Decoders;

internal static class JpegPngDecoder
{
    public static Raster Decode(
        ReadOnlySpan<byte> data,
        DetectedFormat format,
        BufferPool pool,
        IPixelKernels kernels,
        ExecutionRuntime runtime,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var skData = SKData.CreateCopy(data);
        using var codec = SKCodec.Create(skData);
        if (codec is null)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, $"{FormatSignatures.Name(format).ToUpperInvariant()} image could not be decoded.");

        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        var pixels = codec.GetPixels(info, bitmap.GetPixels());
        if (pixels is not SKCodecResult.Success and not SKCodecResult.IncompleteInput)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, $"{FormatSignatures.Name(format).ToUpperInvariant()} pixels could not be decoded.");

        var raster = RasterBridge.FromBitmap(bitmap, pool, kernels, runtime, cancellationToken);
        var origin = (int)codec.EncodedOrigin;
        return Orientation.Apply(raster, origin, runtime, cancellationToken);
    }
}
