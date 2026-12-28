using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Runtime;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Rendering.Skia;

namespace Helix.Adapters.Sources;

internal static class PdfRenderer
{
    public static RenderedPage Render(
        PdfDocument document,
        int pageNumber,
        HelixConfiguration config,
        SecurityBudget budget,
        ExecutionRuntime runtime,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var page = document.GetPage(pageNumber);
        var dpi = Math.Max(36, config.RasterizationDpi);
        var scale = dpi / 72f;
        var width = Math.Max(1, (int)Math.Ceiling(page.Width * scale));
        var height = Math.Max(1, (int)Math.Ceiling(page.Height * scale));
        if ((long)width * height > budget.MaxPagePixels)
        {
            var factor = Math.Sqrt(budget.MaxPagePixels / (double)(width * height));
            scale *= (float)factor;
            width = Math.Max(1, (int)Math.Ceiling(page.Width * scale));
            height = Math.Max(1, (int)Math.Ceiling(page.Height * scale));
        }

        budget.CheckImage(width, height);
        using var bitmap = document.GetPageAsSKBitmap(pageNumber, scale, SKColors.White);
        cancellationToken.ThrowIfCancellationRequested();
        var raster = CopyBitmap(bitmap, runtime);
        var toPage = Transform.Scale(page.Width / Math.Max(1, raster.Width), page.Height / Math.Max(1, raster.Height));
        return new RenderedPage(raster, toPage);
    }

    private static Raster CopyBitmap(SKBitmap bitmap, ExecutionRuntime runtime)
    {
        var raster = Raster.Create(runtime.Buffers, bitmap.Width, bitmap.Height, clear: false);
        var destination = raster.Pixels;
        if (bitmap.ColorType == SKColorType.Bgra8888 && bitmap.RowBytes == raster.Stride)
        {
            bitmap.GetPixelSpan().CopyTo(destination);
            return raster;
        }

        for (var y = 0; y < bitmap.Height; y++)
        {
            var row = raster.Row(y);
            for (var x = 0; x < bitmap.Width; x++)
            {
                var color = bitmap.GetPixel(x, y);
                var offset = x * 4;
                row[offset] = color.Blue;
                row[offset + 1] = color.Green;
                row[offset + 2] = color.Red;
                row[offset + 3] = color.Alpha;
            }
        }

        return raster;
    }
}
