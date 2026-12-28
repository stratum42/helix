namespace Helix.Tests;

public class ConcurrencyTests
{
    [Fact]
    public async Task Pages_overlap_across_pipeline_stages()
    {
        using var server = new FakeVisionServer();
        var entered = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.BeforeResponse = async (_, ct) =>
        {
            if (Interlocked.Increment(ref entered) == 2)
                release.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(45), ct);
        };

        var config = HelixConfiguration.Default;
        config.ProgrammaticOcrEnabled = false;
        config.TesseractEnabled = false;
        config.MaxDegreeOfParallelism = 2;
        config.PrimaryVision = server.Endpoint();
        config.PrimaryVision.Timeout = TimeSpan.FromSeconds(90);
        var pages = new[]
        {
            new PageImage { PageNumber = 1, Bytes = FixtureFactory.TextPng("ONE"), MediaType = "image/png" },
            new PageImage { PageNumber = 2, Bytes = FixtureFactory.TextPng("TWO"), MediaType = "image/png" }
        };

        var result = await new HelixExtractor().ExtractAsync(pages, config);
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Equal(2, result.Document.Pages.Length);
        Assert.True(entered >= 2);
    }

    [Fact]
    public async Task Parallelism_of_one_completes_without_deadlock()
    {
        using var server = new FakeVisionServer();
        var config = HelixConfiguration.Default;
        config.ProgrammaticOcrEnabled = false;
        config.TesseractEnabled = false;
        config.MaxDegreeOfParallelism = 1;
        config.PrimaryVision = server.Endpoint();
        using var stream = new MemoryStream(ImageFixtures.Tiff(pages: 2));
        var result = await new HelixExtractor().ExtractAsync(stream, config).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Equal(2, result.Document.Pages.Length);
    }

    [Fact]
    public async Task Simultaneous_invocations_stay_isolated()
    {
        using var first = new FakeVisionServer { Content = """{"contract":"helix.vision.v2","blocks":[{"type":"paragraph","text":"FIRST","confidence":0.9,"box":[0.1,0.1,0.4,0.2]}]}""" };
        using var second = new FakeVisionServer { Content = """{"contract":"helix.vision.v2","blocks":[{"type":"paragraph","text":"SECOND","confidence":0.9,"box":[0.1,0.1,0.4,0.2]}]}""" };
        var a = HelixConfiguration.Default;
        a.ProgrammaticOcrEnabled = false;
        a.TesseractEnabled = false;
        a.PrimaryVision = first.Endpoint();
        var b = HelixConfiguration.Default;
        b.ProgrammaticOcrEnabled = false;
        b.TesseractEnabled = false;
        b.PrimaryVision = second.Endpoint();
        var pages = new[] { new PageImage { PageNumber = 1, Bytes = FixtureFactory.TextPng(), MediaType = "image/png" } };

        var results = await Task.WhenAll(
            new HelixExtractor().ExtractAsync(pages, a),
            new HelixExtractor().ExtractAsync(pages, b));

        Assert.True(results[0].Succeeded, results[0].Error?.Message);
        Assert.True(results[1].Succeeded, results[1].Error?.Message);
        Assert.Contains("FIRST", results[0].Document.Pages[0].Blocks[0].Text);
        Assert.Contains("SECOND", results[1].Document.Pages[0].Blocks[0].Text);
    }
}
