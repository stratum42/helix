using Helix;

namespace Helix.Tests;

public class StoredExtractionTests
{
    [Fact]
    public async Task Stored_extraction_reads_committed_records_and_deletes_the_store_on_dispose()
    {
        var directory = Path.Combine(Path.GetTempPath(), "helix-stored-" + Guid.NewGuid().ToString("N"));
        var config = HelixConfiguration.Default;
        config.Storage = new StorageSettings
        {
            Directory = directory,
            MaxDiskBytes = 512L * 1024L * 1024L,
            RetainAfterSuccess = false,
            RetentionPeriod = TimeSpan.FromDays(1)
        };

        using var stream = new MemoryStream(FixtureFactory.SimpleDocx());
        var result = await new HelixExtractor().ExtractStoredAsync(stream, config);
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Equal(1, result.PageCount);
        Assert.False(string.IsNullOrWhiteSpace(result.Format));

        var storePath = Path.Combine(directory, "helix-" + result.Extraction.Id);
        Assert.True(Directory.Exists(storePath));

        var pages = new List<Page>();
        await foreach (var page in result.Extraction.ReadPagesAsync())
            pages.Add(page);
        var units = new List<EmbeddingUnit>();
        await foreach (var unit in result.Extraction.ReadEmbeddingsAsync())
            units.Add(unit);
        var lexemes = new List<Lexeme>();
        await foreach (var lexeme in result.Extraction.ReadLexemesAsync())
            lexemes.Add(lexeme);
        var trigrams = new List<Trigram>();
        await foreach (var trigram in result.Extraction.ReadTrigramsAsync())
            trigrams.Add(trigram);

        Assert.Single(pages);
        Assert.Contains(pages[0].Blocks, block => block.Text.Contains("Quarterly revenue", StringComparison.Ordinal));
        Assert.Contains(units, unit => unit.Text.Contains("Quarterly revenue rose in the western region.", StringComparison.Ordinal));
        Assert.NotEmpty(lexemes);
        Assert.NotEmpty(trigrams);

        var id = result.Extraction.Id;
        await result.Extraction.DisposeAsync();
        Assert.False(Directory.Exists(Path.Combine(directory, "helix-" + id)));
    }
}
