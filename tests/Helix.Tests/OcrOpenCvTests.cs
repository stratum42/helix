using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Imaging;
using Helix.Adapters.Ocr;
using Helix.Adapters.Runtime;
using SkiaSharp;

namespace Helix.Tests;

public class OcrOpenCvTests
{
    [Fact]
    public void Language_codes_map_to_tesseract_traineddata_names()
    {
        Assert.Equal("eng", TessDataCatalog.TrainedDataName("en"));
        Assert.Equal("fra", TessDataCatalog.TrainedDataName("fr"));
        Assert.Equal("deu", TessDataCatalog.TrainedDataName("de"));
        Assert.Equal("ell", TessDataCatalog.TrainedDataName("el"));
        Assert.Equal("bul", TessDataCatalog.TrainedDataName("bg"));
        var config = HelixConfiguration.Default;
        config.Languages = ["en", "fr"];
        Assert.Equal("eng+fra", TessDataCatalog.LanguageString(config));
    }

    [Fact]
    public void Tessdata_is_discovered_from_linux_locations_when_present()
    {
        var config = HelixConfiguration.Default;
        config.Languages = ["en"];
        if (!TessDataCatalog.TryResolve(config, out var path, out var languages))
            return;
        Assert.True(Directory.Exists(path));
        Assert.Contains("eng", languages);
        Assert.True(File.Exists(Path.Combine(path, "eng.traineddata")));
    }

    [Fact]
    public void Missing_explicit_tessdata_path_is_rejected()
    {
        var config = HelixConfiguration.Default;
        config.TessDataPath = Path.Combine(Path.GetTempPath(), "helix-missing-tessdata");
        var ex = Assert.Throws<HelixException>(() => HelixConfiguration.Load(WriteConfig(config)));
        Assert.Equal(HelixErrorKind.InvalidConfiguration, ex.Kind);
    }

    [Fact]
    public async Task Tesseract_only_ocr_reads_a_text_image_when_tessdata_is_present()
    {
        var probe = HelixConfiguration.Default;
        probe.Languages = ["en"];
        if (!TessDataCatalog.TryResolve(probe, out _, out _))
            return;

        using var server = new FakeVisionServer
        {
            Content = """{"contract":"helix.vision.v2","modelVersion":"fake-1","blocks":[{"type":"paragraph","text":"HELIX","confidence":0.4,"box":[0.05,0.05,0.9,0.4]}]}"""
        };
        var config = HelixConfiguration.Default;
        config.ProgrammaticOcrEnabled = false;
        config.TesseractEnabled = true;
        config.Languages = ["en"];
        config.PrimaryVision = server.Endpoint();
        var pages = new[] { new PageImage { PageNumber = 1, Bytes = FixtureFactory.TextPng("HELIX"), MediaType = "image/png" } };
        var result = await new HelixExtractor().ExtractAsync(pages, config);
        Assert.True(result.Succeeded, result.Error?.Message);
        var text = string.Join(" ", result.Document.Pages.SelectMany(page => page.Blocks).Select(block => block.Text));
        Assert.Contains("HELIX", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Dual_engine_ocr_keeps_recognized_text()
    {
        var probe = HelixConfiguration.Default;
        probe.Languages = ["en"];
        if (!TessDataCatalog.TryResolve(probe, out _, out _))
            return;

        using var server = new FakeVisionServer
        {
            Content = """{"contract":"helix.vision.v2","modelVersion":"fake-1","blocks":[{"type":"paragraph","text":"HELIX","confidence":0.4,"box":[0.05,0.05,0.9,0.4]}]}"""
        };
        var config = HelixConfiguration.Default;
        config.ProgrammaticOcrEnabled = true;
        config.TesseractEnabled = true;
        config.MaxDegreeOfParallelism = 4;
        config.Languages = ["en"];
        config.PrimaryVision = server.Endpoint();
        var pages = new[] { new PageImage { PageNumber = 1, Bytes = FixtureFactory.TextPng("HELIX"), MediaType = "image/png" } };
        var result = await new HelixExtractor().ExtractAsync(pages, config);
        Assert.True(result.Succeeded, result.Error?.Message);
        var text = string.Join(" ", result.Document.Pages.SelectMany(page => page.Blocks).Select(block => block.Text));
        Assert.Contains("HELIX", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Parallel_ocr_returns_both_engines()
    {
        var probe = HelixConfiguration.Default;
        probe.Languages = ["en"];
        if (!TessDataCatalog.TryResolve(probe, out _, out _))
            return;

        var config = HelixConfiguration.Default;
        config.ProgrammaticOcrEnabled = true;
        config.TesseractEnabled = true;
        config.MaxDegreeOfParallelism = 4;
        config.Languages = ["en"];
        using var runtime = new ExecutionRuntime(config.MaxDegreeOfParallelism, config.MaxMemoryBytes, CancellationToken.None);
        using var raster = RasterCodec.Decode(FixtureFactory.TextPng("HELIX"), new SecurityBudget(config), runtime);
        var engines = OcrEngineFactory.Create(config);
        try
        {
            Assert.Contains(engines, engine => engine.Name == "tesseract");
            Assert.Contains(engines, engine => engine.Name == "paddle");
            var results = await Task.WhenAll(engines.Select(engine =>
                engine.Recognize(raster, OcrScript.Latin, ImageProfile.Screenshot, CancellationToken.None)));
            Assert.Equal(engines.Count, results.Length);
            Assert.Contains(results, result => result.Engine.Contains("tesseract", StringComparison.OrdinalIgnoreCase) && result.Tokens.Length > 0);
            Assert.Contains(results, result => result.Engine.Contains("paddle", StringComparison.OrdinalIgnoreCase) && result.Tokens.Length > 0);
        }
        finally
        {
            foreach (var engine in engines)
                engine.Dispose();
        }
    }

    [Fact]
    public async Task Default_ocr_path_reads_a_text_image()
    {
        using var server = new FakeVisionServer
        {
            Content = """{"contract":"helix.vision.v2","modelVersion":"fake-1","blocks":[{"type":"paragraph","text":"HELIX","confidence":0.4,"box":[0.05,0.05,0.9,0.4]}]}"""
        };
        var config = HelixConfiguration.Default;
        config.Languages = ["en"];
        config.PrimaryVision = server.Endpoint();
        var pages = new[] { new PageImage { PageNumber = 1, Bytes = FixtureFactory.TextPng("HELIX"), MediaType = "image/png" } };
        var result = await new HelixExtractor().ExtractAsync(pages, config);
        Assert.True(result.Succeeded, result.Error?.Message);
        var text = string.Join(" ", result.Document.Pages.SelectMany(page => page.Blocks).Select(block => block.Text));
        Assert.Contains("HELIX", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OpenCv_preprocessing_records_contrast_steps_on_a_screenshot()
    {
        var config = HelixConfiguration.Default;
        config.ImageProfile = ImageProfile.Screenshot;
        using var runtime = new ExecutionRuntime(1, config.MaxMemoryBytes, CancellationToken.None);
        using var raster = RasterCodec.Decode(FixtureFactory.TextPng(), new SecurityBudget(config), runtime);
        using var prepared = new ImagePreprocessor(config, runtime).Prepare(new RenderedPage(raster.Retain(), Transform.Identity), DocumentKind.Png, CancellationToken.None);
        Assert.Contains("contrast", prepared.Steps);
        Assert.True(prepared.Ocr.Width > 0);
        Assert.Contains("opencv", prepared.Steps);
    }

    [Fact]
    public void OpenCv_deskew_or_fallback_prepares_a_rotated_scan()
    {
        var config = HelixConfiguration.Default;
        config.ImageProfile = ImageProfile.Photo;
        using var runtime = new ExecutionRuntime(1, config.MaxMemoryBytes, CancellationToken.None);
        using var raster = RasterCodec.Decode(RotatedScan(), new SecurityBudget(config), runtime);
        using var prepared = new ImagePreprocessor(config, runtime).Prepare(new RenderedPage(raster.Retain(), Transform.Identity), DocumentKind.Png, CancellationToken.None);
        Assert.True(prepared.Color.Width > 0);
        Assert.True(prepared.Steps.Length > 0);
        Assert.Contains("opencv", prepared.Steps);
    }

    private static byte[] RotatedScan()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(240, 160, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            canvas.RotateDegrees(6);
            using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            using var font = new SKFont(SKTypeface.Default, 28);
            canvas.DrawText("SCAN LINE", 20, 80, SKTextAlign.Left, font, paint);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 95);
        return data.ToArray();
    }

    private static string WriteConfig(HelixConfiguration config)
    {
        var path = Path.Combine(Path.GetTempPath(), "helix-tess-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, $$"""{ "tessDataPath": "{{config.TessDataPath}}" }""");
        return path;
    }
}
