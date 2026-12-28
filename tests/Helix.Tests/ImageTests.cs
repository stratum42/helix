using System.Text;
using BitMiracle.LibTiff.Classic;
using Helix.Adapters.Contracts;
using Helix.Adapters.Imaging;
using Helix.Adapters.Runtime;
using Helix.Adapters.Sources;
using SkiaSharp;

namespace Helix.Tests;

public class ImageTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void Jpeg_exif_orientation_is_applied(int orientation)
    {
        var config = HelixConfiguration.Default;
        using var runtime = new ExecutionRuntime(2, config.MaxMemoryBytes, CancellationToken.None);
        using var source = ImageSource.Open(
            ImageFixtures.JpegWithOrientation((ushort)orientation), config, new SecurityBudget(config), runtime, CancellationToken.None);
        using var rendered = source.RenderPage(0, CancellationToken.None);
        Assert.Equal(orientation >= 5 ? 40 : 80, rendered.Image.Width);
        Assert.Equal(orientation >= 5 ? 80 : 40, rendered.Image.Height);
        Assert.Equal(rendered.Image.Width, source.Pages[0].Width);
    }

    [Fact]
    public void Transparent_png_is_composited_on_white()
    {
        var config = HelixConfiguration.Default;
        using var runtime = new ExecutionRuntime(2, config.MaxMemoryBytes, CancellationToken.None);
        using var image = RasterCodec.Decode(
            ImageFixtures.Encode(SKEncodedImageFormat.Png, transparent: true), new SecurityBudget(config), runtime);
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, image.Pixels[..4].ToArray());
    }

    [Theory]
    [InlineData(Compression.NONE)]
    [InlineData(Compression.LZW)]
    [InlineData(Compression.ADOBE_DEFLATE)]
    [InlineData(Compression.PACKBITS)]
    public async Task Multipage_tiff_returns_each_page(Compression compression)
    {
        using var server = new FakeVisionServer();
        var config = HelixConfiguration.Default;
        config.ProgrammaticOcrEnabled = false;
        config.TesseractEnabled = false;
        config.PrimaryVision = server.Endpoint();
        using var stream = new MemoryStream(ImageFixtures.Tiff(compression, 3));
        var result = await new HelixExtractor().ExtractAsync(stream, config);
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Equal(new[] { 1, 2, 3 }, result.Document.Pages.Select(p => p.Number));
        Assert.Equal(3, server.Requests);
    }

    [Fact]
    public void Tiff_open_validates_headers_without_decoding_pages()
    {
        var config = HelixConfiguration.Default;
        using var runtime = new ExecutionRuntime(2, config.MaxMemoryBytes, CancellationToken.None);
        using var source = ImageSource.Open(
            ImageFixtures.Tiff(pages: 3), config, new SecurityBudget(config), runtime, CancellationToken.None);
        var tiff = Assert.IsType<TiffDocumentSource>(source);
        Assert.Equal(3, tiff.Pages.Count);
        Assert.Equal(0, tiff.DecodedPages);
        using var rendered = tiff.RenderPage(1, CancellationToken.None);
        Assert.True(rendered.Image.Width > 0);
        Assert.Equal(1, tiff.DecodedPages);
    }

    [Fact]
    public async Task Native_svg_extracts_transformed_text_without_vision()
    {
        using var stream = new MemoryStream(ImageFixtures.Svg());
        var result = await new HelixExtractor().ExtractAsync(stream, HelixConfiguration.Default);
        Assert.True(result.Succeeded, result.Error?.Message);
        var block = Assert.Single(result.Document.Pages[0].Blocks);
        Assert.Equal("Native SVG text", block.Text);
        Assert.Equal(40, block.Bounds.X, 3);
        Assert.Equal(46, block.Bounds.Y, 3);
    }

    [Fact]
    public void Svg_with_doctype_is_rejected()
    {
        var config = HelixConfiguration.Default;
        using var runtime = new ExecutionRuntime(1, config.MaxMemoryBytes, CancellationToken.None);
        var svg = Encoding.UTF8.GetBytes(
            """<!DOCTYPE svg [<!ENTITY xxe SYSTEM "file:///etc/passwd">]><svg xmlns="http://www.w3.org/2000/svg" width="10" height="10"><text>&xxe;</text></svg>""");
        var error = Assert.Throws<HelixException>(() =>
            ImageSource.Open(svg, config, new SecurityBudget(config), runtime, CancellationToken.None));
        Assert.Equal(HelixErrorKind.ContentDisarmRejection, error.Kind);
    }

    [Fact]
    public async Task Oversized_image_is_rejected_before_model_calls()
    {
        using var server = new FakeVisionServer();
        var config = HelixConfiguration.Default;
        config.MaxPagePixels = 100;
        config.PrimaryVision = server.Endpoint();
        using var stream = new MemoryStream(FixtureFactory.TextPng());
        var result = await new HelixExtractor().ExtractAsync(stream, config);
        Assert.False(result.Succeeded);
        Assert.Equal(HelixErrorKind.ZipBombRejection, result.Error.Kind);
        Assert.Equal(0, server.Requests);
    }

    [Fact]
    public async Task Canceled_extraction_returns_canceled_error()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var stream = new MemoryStream(FixtureFactory.SimpleDocx());
        var result = await new HelixExtractor().ExtractAsync(stream, HelixConfiguration.Default, cancellation.Token);
        Assert.False(result.Succeeded);
        Assert.Equal(HelixErrorKind.Canceled, result.Error.Kind);
    }

    [Fact]
    public async Task Checkpoint_resumes_only_unfinished_pages_and_rejects_other_documents()
    {
        using var server = new FakeVisionServer();
        var config = HelixConfiguration.Default;
        config.ProgrammaticOcrEnabled = false;
        config.TesseractEnabled = false;
        config.MaxDegreeOfParallelism = 1;
        config.PrimaryVision = server.Endpoint();
        server.BeforeResponse = (number, _) =>
        {
            server.Fail = number == 2;
            return Task.CompletedTask;
        };
        var tiff = ImageFixtures.Tiff(pages: 2);
        var first = await new HelixExtractor().ExtractAsync(new MemoryStream(tiff), config);
        Assert.False(first.Succeeded);
        Assert.NotEmpty(first.Error.Checkpoint);

        server.BeforeResponse = null;
        server.Fail = false;
        var before = server.Requests;
        var resumed = await new HelixExtractor().ExtractResumableAsync(new MemoryStream(tiff), config, first.Error.Checkpoint);
        Assert.True(resumed.Succeeded, resumed.Error?.Message);
        Assert.Equal(2, resumed.Document.Pages.Length);
        Assert.Equal(before + 1, server.Requests);

        var other = ImageFixtures.Tiff(pages: 3);
        var mismatch = await new HelixExtractor().ExtractResumableAsync(new MemoryStream(other), config, first.Error.Checkpoint);
        Assert.False(mismatch.Succeeded);
        Assert.Equal(HelixErrorKind.InvalidConfiguration, mismatch.Error.Kind);
    }

    [Fact]
    public async Task ResumeAsync_reuses_completed_pages_from_the_recovery_store()
    {
        var directory = Path.Combine(Path.GetTempPath(), "helix-resume-" + Guid.NewGuid().ToString("N"));
        using var server = new FakeVisionServer();
        var config = HelixConfiguration.Default;
        config.ProgrammaticOcrEnabled = false;
        config.TesseractEnabled = false;
        config.MaxDegreeOfParallelism = 1;
        config.PrimaryVision = server.Endpoint();
        config.Storage = new StorageSettings
        {
            Directory = directory,
            MaxDiskBytes = 512L * 1024L * 1024L,
            RetainAfterSuccess = false,
            RetentionPeriod = TimeSpan.FromDays(1)
        };
        server.BeforeResponse = (number, _) =>
        {
            server.Fail = number == 2;
            return Task.CompletedTask;
        };
        var tiff = ImageFixtures.Tiff(pages: 2);
        var first = await new HelixExtractor().ExtractAsync(new MemoryStream(tiff), config);
        Assert.False(first.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(first.Error.RecoveryId));

        server.BeforeResponse = null;
        server.Fail = false;
        var before = server.Requests;
        var resumed = await new HelixExtractor().ResumeAsync(first.Error.RecoveryId, config);
        Assert.True(resumed.Succeeded, resumed.Error?.Message);
        Assert.Equal(2, resumed.Document.Pages.Length);
        Assert.Equal(before + 1, server.Requests);
    }
}
