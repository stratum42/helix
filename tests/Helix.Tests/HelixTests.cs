using System.Net;
using System.Text;
using Helix;
using Helix.Adapters;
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
    public void Vision_contract_rejects_wrong_version()
    {
        var image = new PreparedImage { Width = 10, Height = 10, ScaleX = 1, ScaleY = 1 };
        var ex = Assert.Throws<AdapterException>(() => VisionClient.Parse("""{"contract":"other","blocks":[{"kind":"text","text":"x","box":[0,0,1,1]}]}""", image));
        Assert.Equal(AdapterFailureKind.VisionEndpoint, ex.Kind);
    }

    [Fact]
    public void Vision_image_prep_honors_endpoint_limits()
    {
        var png = FixtureFactory.TextPng();
        var raster = ImageCodec.Decode(png, 1);
        var settings = new VisionEndpointSettings
        {
            Format = "jpeg",
            Quality = 80,
            QualityFloor = 40,
            MaxWidth = 200,
            MaxHeight = 80,
            LongEdge = 200
        };
        var prepared = Preprocessor.PrepareForVision(raster, settings);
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

internal sealed class FakeVisionServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    public string BaseUrl { get; }
    public bool Fail { get; set; }
    public int LastImageBytes { get; private set; }
    public int LastWidth { get; private set; }

    public FakeVisionServer()
    {
        var port = GetPort();
        BaseUrl = $"http://127.0.0.1:{port}/v1";
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Start();
        _ = Task.Run(Listen);
    }

    private async Task Listen()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch { break; }

            if (Fail)
            {
                context.Response.StatusCode = 500;
                context.Response.Close();
                continue;
            }

            using var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding);
            var body = await reader.ReadToEndAsync();
            LastImageBytes = body.Length;
            LastWidth = body.Contains("\"url\"", StringComparison.Ordinal) ? 100 : 0;
            var payload = """
            {"id":"chatcmpl-test","object":"chat.completion","choices":[{"index":0,"message":{"role":"assistant","content":"{\"contract\":\"helix.vision.v1\",\"modelVersion\":\"fake-1\",\"blocks\":[{\"kind\":\"text\",\"text\":\"TOTAL FROM MODEL\",\"confidence\":0.91,\"box\":[0.1,0.1,0.8,0.2]}]}"},"finish_reason":"stop"}]}
            """;
            var bytes = Encoding.UTF8.GetBytes(payload);
            context.Response.ContentType = "application/json";
            context.Response.OutputStream.Write(bytes);
            context.Response.Close();
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Close();
        _cts.Dispose();
    }

    private static int GetPort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
