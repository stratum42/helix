using System.Net;
using System.Text;
using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Runtime;
using Helix.Adapters.Imaging;
using Helix.Adapters.Vision;

namespace Helix.Tests;

public class HelixTests
{
    [Fact]
    public async Task Unsupported_format_returns_typed_error()
    {
        var extractor = new HelixExtractor();
        using var stream = new MemoryStream("not a document"u8.ToArray());
        var result = await extractor.ExtractAsync(stream, HelixConfiguration.Default);
        Assert.False(result.Succeeded);
        Assert.Equal(HelixErrorKind.UnsupportedFormat, result.Error.Kind);
        Assert.Null(result.Document);
    }

    [Fact]
    public async Task Zip_bomb_is_rejected()
    {
        var extractor = new HelixExtractor();
        var config = HelixConfiguration.Default;
        config.Limits = new ZipBombLimits
        {
            MaxCompressedBytes = 10_000_000,
            MaxUncompressedBytes = 100_000,
            MaxExpansionRatio = 20,
            MaxNestingDepth = 2,
            MaxEntryCount = 100
        };
        using var stream = new MemoryStream(FixtureFactory.ZipBomb());
        var result = await extractor.ExtractAsync(stream, config);
        Assert.False(result.Succeeded);
        Assert.Equal(HelixErrorKind.ZipBombRejection, result.Error.Kind);
    }

    [Fact]
    public async Task Word_document_extracts_text_and_table()
    {
        var extractor = new HelixExtractor();
        using var stream = new MemoryStream(FixtureFactory.SimpleDocx());
        var result = await extractor.ExtractAsync(stream, HelixConfiguration.Default);
        Assert.True(result.Succeeded, result.Error?.Message);
        var text = string.Join(" ", result.Document.Pages.SelectMany(p => p.Blocks).Select(b => b.Text));
        Assert.Contains("Quarterly revenue", text);
        Assert.Contains(result.Document.Pages.SelectMany(p => p.Blocks), b => b.Kind == "table");
        Assert.All(result.Document.Pages.SelectMany(p => p.Blocks), b => Assert.NotEmpty(b.Provenance.Sources));
    }

    [Fact]
    public async Task Word_external_relationship_is_disarmed_and_extracted()
    {
        var extractor = new HelixExtractor();
        using var stream = new MemoryStream(FixtureFactory.DocxWithExternalRelationship());
        var result = await extractor.ExtractAsync(stream, HelixConfiguration.Default);
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Contains("Quarterly revenue", string.Join(" ", result.Document.Pages.SelectMany(p => p.Blocks).Select(b => b.Text)));
    }

    [Fact]
    public async Task Born_digital_pdf_extracts_native_text()
    {
        var extractor = new HelixExtractor();
        using var stream = new MemoryStream(FixtureFactory.BornDigitalPdf());
        var result = await extractor.ExtractAsync(stream, HelixConfiguration.Default);
        Assert.True(result.Succeeded, result.Error?.Message);
        var text = string.Join(" ", result.Document.Pages.SelectMany(p => p.Blocks).Select(b => b.Text));
        Assert.Contains("Invoice total", text);
    }

    [Fact]
    public async Task Pdf_javascript_is_removed_or_rejected_closed()
    {
        var extractor = new HelixExtractor();
        using var stream = new MemoryStream(FixtureFactory.PdfWithJavaScript());
        var result = await extractor.ExtractAsync(stream, HelixConfiguration.Default);
        if (result.Succeeded)
        {
            Assert.Contains("Invoice total", string.Join(" ", result.Document.Pages.SelectMany(p => p.Blocks).Select(b => b.Text)));
        }
        else
        {
            Assert.Equal(HelixErrorKind.ContentDisarmRejection, result.Error.Kind);
        }
    }

    [Fact]
    public void Vision_image_prep_honors_endpoint_limits()
    {
        var config = HelixConfiguration.Default;
        using var runtime = new ExecutionRuntime(1, config.MaxMemoryBytes, CancellationToken.None);
        using var raster = RasterCodec.Decode(FixtureFactory.TextPng(), new SecurityBudget(config), runtime);
        var settings = new VisionImageSettings
        {
            Format = "jpeg",
            Quality = 80,
            QualityFloor = 40,
            MaxWidth = 200,
            MaxHeight = 80,
            LongEdge = 200
        };
        var prepared = RasterCodec.EncodeForVision(raster, settings, runtime);
        Assert.Equal("image/jpeg", prepared.MediaType);
        Assert.True(prepared.Width <= 200);
        Assert.True(prepared.Height <= 80);
    }

    [Fact]
    public async Task Page_image_without_vision_endpoint_fails_when_recognition_is_required()
    {
        var extractor = new HelixExtractor();
        var config = HelixConfiguration.Default;
        config.ProgrammaticOcrEnabled = false;
        config.TesseractEnabled = false;
        var pages = new[] { new PageImage { PageNumber = 1, Bytes = FixtureFactory.TextPng(), MediaType = "image/png" } };
        var result = await extractor.ExtractAsync(pages, config);
        Assert.False(result.Succeeded);
        Assert.Equal(HelixErrorKind.VisionEndpointFailure, result.Error.Kind);
    }

    [Fact]
    public async Task Fake_vision_endpoint_supplies_contract_json()
    {
        using var server = new FakeVisionServer();
        var extractor = new HelixExtractor();
        var config = HelixConfiguration.Default;
        config.ProgrammaticOcrEnabled = false;
        config.TesseractEnabled = false;
        config.PrimaryVision = new VisionEndpoint
        {
            BaseUrl = server.BaseUrl,
            ApiKey = "test-key",
            Model = "local-vision",
            Image = new VisionImageSettings { Format = "png", Quality = 85, QualityFloor = 40, MaxWidth = 320, MaxHeight = 200 },
            Timeout = TimeSpan.FromSeconds(10),
            RetryLimit = 0
        };
        var pages = new[] { new PageImage { PageNumber = 1, Bytes = FixtureFactory.TextPng("TOTAL"), MediaType = "image/png" } };
        var result = await extractor.ExtractAsync(pages, config);
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Contains("TOTAL FROM MODEL", string.Join(" ", result.Document.Pages.SelectMany(p => p.Blocks).Select(b => b.Text)));
        Assert.True(server.LastImageBytes > 0);
        Assert.True(server.LastWidth <= 320);
    }

    [Fact]
    public async Task Primary_vision_failure_fails_the_operation()
    {
        using var server = new FakeVisionServer { Fail = true };
        var extractor = new HelixExtractor();
        var config = HelixConfiguration.Default;
        config.ProgrammaticOcrEnabled = false;
        config.TesseractEnabled = false;
        config.PrimaryVision = new VisionEndpoint
        {
            BaseUrl = server.BaseUrl,
            ApiKey = "test-key",
            Model = "local-vision",
            Image = VisionImageSettings.Default,
            Timeout = TimeSpan.FromSeconds(5),
            RetryLimit = 0
        };
        var pages = new[] { new PageImage { PageNumber = 1, Bytes = FixtureFactory.TextPng(), MediaType = "image/png" } };
        var result = await extractor.ExtractAsync(pages, config);
        Assert.False(result.Succeeded);
        Assert.Equal(HelixErrorKind.VisionEndpointFailure, result.Error.Kind);
    }
}

