using Helix;

namespace Helix.Tests;

public class EmbeddingPipelineTests
{
    [Fact]
    public async Task Extraction_embeds_whole_structural_units_and_records_lexemes()
    {
        using var server = new FakeEmbeddingServer();
        var config = HelixConfiguration.Default;
        config.Embeddings = server.Endpoint(256);
        config.Storage = new StorageSettings
        {
            Directory = Path.Combine(Path.GetTempPath(), "helix-embed-" + Guid.NewGuid().ToString("N")),
            MaxDiskBytes = 512L * 1024L * 1024L,
            RetainAfterSuccess = false,
            RetentionPeriod = TimeSpan.FromDays(1)
        };

        using var stream = new MemoryStream(FixtureFactory.SimpleDocx());
        var result = await new HelixExtractor().ExtractAsync(stream, config);

        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.NotEmpty(result.Document.Embeddings);
        Assert.All(result.Document.Embeddings, unit =>
        {
            Assert.Equal(256, unit.Vector.Length);
            Assert.Equal(256, unit.Dimensions);
            Assert.Equal("local-embed", unit.Model);
            Assert.Equal(1, unit.PartCount);
            Assert.False(string.IsNullOrWhiteSpace(unit.Text));
        });
        Assert.Contains(result.Document.Embeddings, unit => unit.Text.Contains("Quarterly revenue rose in the western region.", StringComparison.Ordinal));
        Assert.NotEmpty(result.Document.Lexemes);
        Assert.NotEmpty(result.Document.Trigrams);
        Assert.Contains(result.Document.Inference, item => item.Kind == InferenceKind.Embedding && item.Succeeded);
        Assert.DoesNotContain(server.Batches.SelectMany(batch => batch), text => text.Length == 0);
        Assert.All(server.Batches, batch => Assert.All(batch, text => Assert.Contains(result.Document.Embeddings, unit => unit.Text == text)));
    }

    [Fact]
    public async Task Extraction_without_an_embedding_endpoint_still_returns_structural_units()
    {
        var config = HelixConfiguration.Default;
        config.Storage = new StorageSettings
        {
            Directory = Path.Combine(Path.GetTempPath(), "helix-units-" + Guid.NewGuid().ToString("N")),
            MaxDiskBytes = 512L * 1024L * 1024L,
            RetainAfterSuccess = false,
            RetentionPeriod = TimeSpan.FromDays(1)
        };

        using var stream = new MemoryStream(FixtureFactory.SimpleDocx());
        var result = await new HelixExtractor().ExtractAsync(stream, config);

        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.NotEmpty(result.Document.Embeddings);
        Assert.All(result.Document.Embeddings, unit => Assert.Empty(unit.Vector));
        Assert.Contains(result.Document.Embeddings, unit => unit.Text.Contains("Quarterly revenue rose in the western region.", StringComparison.Ordinal));
    }
}
