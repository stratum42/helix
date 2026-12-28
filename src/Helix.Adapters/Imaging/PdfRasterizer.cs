using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Rendering.Skia;

namespace Helix.Adapters.Imaging;

public static class PdfRasterizer
{
    public static int PageCount(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        return document.NumberOfPages;
    }

    public static RasterImage RenderPage(byte[] pdf, int pageNumber, int dpi, int maxPixels)
    {
        using var document = PdfDocument.Open(pdf);
        document.AddSkiaPageFactory();
        var page = document.GetPage(pageNumber);
        var scale = dpi / 72f;
        var width = (int)Math.Ceiling(page.Width * scale);
        var height = (int)Math.Ceiling(page.Height * scale);
        if ((long)width * height > maxPixels)
        {
            var factor = Math.Sqrt(maxPixels / (double)(width * height));
            scale *= (float)factor;
        }

        using var bitmap = document.GetPageAsSKBitmap(pageNumber, scale, SKColors.White);
        return ImageCodec.FromBitmap(bitmap, pageNumber, ["rasterize"]);
    }
}
