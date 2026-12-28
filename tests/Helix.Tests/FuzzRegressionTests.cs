using Helix.Adapters.Contracts;
using Helix.Adapters.Imaging.Decoders;
using Helix.Adapters.Runtime;
using Helix.Adapters.Sources;

namespace Helix.Tests;

public class FuzzRegressionTests
{
    [Fact]
    public async Task Mutated_inputs_return_a_document_or_typed_error()
    {
        var seeds = new[]
        {
            FixtureFactory.SimpleDocx(),
            FixtureFactory.BornDigitalPdf(),
            ImageFixtures.Encode(SkiaSharp.SKEncodedImageFormat.Png, 32, 24),
            ImageFixtures.Svg()
        };
        var random = new Random(3314);
        var extractor = new HelixExtractor();
        var config = HelixConfiguration.Default;
        config.ProgrammaticOcrEnabled = false;
        config.TesseractEnabled = false;
        config.MaxDegreeOfParallelism = 1;

        for (var i = 0; i < 40; i++)
        {
            var data = seeds[i % seeds.Length].ToArray();
            if (data.Length > 0)
                data[random.Next(data.Length)] ^= (byte)(1 << random.Next(8));
            using var stream = new MemoryStream(data);
            var result = await extractor.ExtractAsync(stream, config);
            if (result.Succeeded)
                Assert.NotNull(result.Document);
            else
                Assert.NotEqual(HelixErrorKind.InternalFailure, result.Error.Kind);
        }
    }

    [Fact]
    public async Task Mutated_tiff_decode_returns_a_typed_error()
    {
        using var server = new FakeVisionServer();
        var config = HelixConfiguration.Default;
        config.ProgrammaticOcrEnabled = false;
        config.TesseractEnabled = false;
        config.PrimaryVision = server.Endpoint();
        var data = Convert.FromBase64String(
            "SUkqAIoAAAAAAAAAAAAAAIA/4FA4JBYNB4RCYVC4ZDYdD4hEYlE4pFYtF4xGY1G45HY9H5BIZFI5JJX+AJRKZVK5ZLZdL5hMZlM5pNZtN5xOZ1O55PZ9P6BQaFQ6JRaNR5rJqVS6ZTadT6hUalU6pVatV6xWa1W65Xa9X7BYbFY7JZbNZ7RaYVAQCgAAAQMAAQAAAEAAAAABAQMAAQAAADAAAAACAQMAAQAAAAgAAAADAQMAAQAAAAUAAAAGAQMAAQAAAAEAAAARAQQAAQAAABAAAAAVAQMAAwAAAAEAAAAWAQMAAQAAADAAAAAXAQQAAQAAAHoAAAAcAQMAAQAAAAEAAACCAQAAgD/gUDgkFg0HhEJhULhkNh0PiERiUTikVi0XjEZjUbjkdj0fkEhkUjkklf4AlEplUrlktl0vmExmUzmm1m03nE5nU7nk9n0/oFBoVDolFo1HmsmpVLplNp1PqFRqVTqlVq1XrFZrVbrldr1fsFhsVjslls1ntFphUBAKAAABAwABAAAAQAAAAAEBAwABAAAAMAAAAAIBAwABAAAACAAAAAMBAwABAAAABQAAAAYBAwABAAAAAQAAABEBBAABAAAACAEAABUBAwABAAAAAQAAABYBAwABAAAAMAAAABcBBAABAAAAegAAABwBAwABAAAAAQAAAAAAAAA=");
        using var stream = new MemoryStream(data);
        var result = await new HelixExtractor().ExtractAsync(stream, config);
        if (result.Succeeded)
            Assert.NotNull(result.Document);
        else
            Assert.NotEqual(HelixErrorKind.InternalFailure, result.Error.Kind);
    }

    [Fact]
    public async Task Svg_infinite_transform_does_not_produce_non_finite_bounds()
    {
        using var server = new FakeVisionServer();
        var config = HelixConfiguration.Default;
        config.ProgrammaticOcrEnabled = false;
        config.TesseractEnabled = false;
        config.Languages = ["en"];
        config.DetectHandwriting = false;
        config.PrimaryVision = server.Endpoint();
        var svg = System.Text.Encoding.UTF8.GetBytes(
            """
            <svg xmlns="http://www.w3.org/2000/svg" width="400" height="200" viewBox="0 0 400 200">
              <g transform="matrix(1e309 0 0 1 0 0)"><text>x</text></g>
            </svg>
            """);
        using var stream = new MemoryStream(svg);
        var result = await new HelixExtractor().ExtractAsync(stream, config);
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.All(result.Document.Pages.SelectMany(p => p.Blocks), block =>
        {
            Assert.True(double.IsFinite(block.Bounds.X));
            Assert.True(double.IsFinite(block.Bounds.Y));
            Assert.True(double.IsFinite(block.Bounds.Width));
            Assert.True(double.IsFinite(block.Bounds.Height));
        });
    }

    [Fact]
    public void Svg_doctype_with_internal_subset_is_detected_and_rejected()
    {
        var config = HelixConfiguration.Default;
        using var runtime = new ExecutionRuntime(1, config.MaxMemoryBytes, CancellationToken.None);
        var svg = System.Text.Encoding.UTF8.GetBytes(
            """<!DOCTYPE svg [<!ENTITY xxe SYSTEM "file:///etc/passwd">]><svg xmlns="http://www.w3.org/2000/svg" width="10" height="10"><text>&xxe;</text></svg>""");
        Assert.Equal(DocumentKind.Svg, ImageSource.Detect(svg));
        var error = Assert.Throws<HelixException>(() =>
            ImageSource.Open(svg, config, new SecurityBudget(config), runtime, CancellationToken.None));
        Assert.Equal(HelixErrorKind.ContentDisarmRejection, error.Kind);
    }
}
