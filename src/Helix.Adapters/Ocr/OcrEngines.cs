using Sdcb.SimdPaddleOCR;
using Sdcb.SimdPaddleOCR.Models.ChineseV6Small;
using SkiaSharp;
using Tesseract;

namespace Helix.Adapters.Ocr;

public static class PaddleOcrEngine
{
    private static readonly Lazy<PaddleOcrAll> Engine = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    public static IReadOnlyList<OcrToken> Recognize(RasterImage image)
    {
        var engine = Engine.Value;
        var result = engine.Run(image.Bgra, image.Width, image.Height, image.Stride, ImagePixelFormat.Bgra32);
        var tokens = new List<OcrToken>();
        foreach (var line in result.Lines)
        {
            var box = line.Box;
            var left = Math.Min(Math.Min(box.X1, box.X2), Math.Min(box.X3, box.X4));
            var top = Math.Min(Math.Min(box.Y1, box.Y2), Math.Min(box.Y3, box.Y4));
            var right = Math.Max(Math.Max(box.X1, box.X2), Math.Max(box.X3, box.X4));
            var bottom = Math.Max(Math.Max(box.Y1, box.Y2), Math.Max(box.Y3, box.Y4));
            tokens.Add(new OcrToken
            {
                Text = line.Text ?? "",
                Confidence = line.RecognitionScore,
                Engine = "paddle-ppocrv6-small",
                Bounds = Box.FromEdges(left, top, right, bottom)
            });
        }
        return tokens;
    }

    private static PaddleOcrAll Load()
    {
        var options = new PaddleOcrOptions
        {
            UseDirectionClassification = true,
            LineWorkerCount = Math.Max(1, Environment.ProcessorCount / 2)
        };
        return PaddleOcrAll.Load(ChineseV6SmallModels.Default, options);
    }
}

public static class TesseractOcrEngine
{
    public static IReadOnlyList<OcrToken> Recognize(RasterImage image, string tessDataPath, string language)
    {
        if (string.IsNullOrWhiteSpace(tessDataPath) || !Directory.Exists(tessDataPath))
        {
            throw new AdapterException(AdapterFailureKind.Internal, "Tesseract is enabled but the tessdata directory is missing.");
        }

        using var bitmap = Imaging.ImageCodec.ToBitmap(image);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        using var engine = new TesseractEngine(tessDataPath, string.IsNullOrWhiteSpace(language) ? "eng" : language, EngineMode.Default);
        using var pix = Pix.LoadFromMemory(png.ToArray());
        using var page = engine.Process(pix);
        using var iterator = page.GetIterator();
        var tokens = new List<OcrToken>();
        iterator.Begin();
        do
        {
            if (!iterator.TryGetBoundingBox(PageIteratorLevel.Word, out var rect))
            {
                continue;
            }
            var text = iterator.GetText(PageIteratorLevel.Word);
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }
            tokens.Add(new OcrToken
            {
                Text = text.Trim(),
                Confidence = iterator.GetConfidence(PageIteratorLevel.Word) / 100.0,
                Engine = "tesseract",
                Bounds = Box.FromEdges(rect.X1, rect.Y1, rect.X2, rect.Y2)
            });
        } while (iterator.Next(PageIteratorLevel.Word));
        return tokens;
    }
}
