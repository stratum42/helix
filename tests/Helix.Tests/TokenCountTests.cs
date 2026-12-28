using Helix;
using Helix.Adapters.Language;
using Helix.Processing;

namespace Helix.Tests;

public class TokenCountTests
{
    [Fact]
    public void Caller_counter_splits_a_paragraph_that_the_scalar_estimate_keeps_whole()
    {
        var text = "First sentence stays intact. Second sentence also stays intact.";
        var page = PageOf(text);
        Assert.True(StructuralUnits.estimateTokens(text) < 40);

        var units = StructuralUnits.buildWith(slice => slice.Length, 40, page);

        Assert.True(units.Length >= 2);
        Assert.All(units, unit => Assert.Equal("p1-e1", unit.ElementId));
        Assert.Contains(units, unit => unit.Text.Contains("First sentence stays intact.", StringComparison.Ordinal));
        Assert.Contains(units, unit => unit.Text.Contains("Second sentence also stays intact.", StringComparison.Ordinal));
        Assert.DoesNotContain(units, unit => unit.Text.Contains("First sentence stays intact. Second", StringComparison.Ordinal));
    }

    [Fact]
    public void Tokenizer_file_count_differs_from_the_scalar_estimate()
    {
        var path = WriteTokenizer();
        try
        {
            var counter = TokenizerFile.Load(path);
            Assert.Equal(1, counter("hello"));
            Assert.NotEqual(StructuralUnits.estimateTokens("hello"), counter("hello"));

            var config = HelixConfiguration.Default;
            config.Embeddings = new EmbeddingEndpoint
            {
                TokenizerPath = path,
                MaxContextTokens = 128000,
                BatchSize = 16,
                Dimensions = 2048,
                Timeout = TimeSpan.FromSeconds(30)
            };
            Assert.Equal(1, TokenCount.resolve(config).Invoke("hello"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Caller_counter_wins_when_a_tokenizer_file_is_also_set()
    {
        var path = WriteTokenizer();
        try
        {
            var config = HelixConfiguration.Default;
            config.Embeddings = new EmbeddingEndpoint
            {
                TokenizerPath = path,
                TokenCounter = _ => 7,
                MaxContextTokens = 128000,
                BatchSize = 16,
                Dimensions = 2048,
                Timeout = TimeSpan.FromSeconds(30)
            };

            Assert.Equal(7, TokenCount.resolve(config).Invoke("hello"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Missing_tokenizer_file_is_rejected()
    {
        var config = HelixConfiguration.Default;
        config.Embeddings = new EmbeddingEndpoint
        {
            TokenizerPath = Path.Combine(Path.GetTempPath(), "helix-missing-" + Guid.NewGuid().ToString("N") + ".json"),
            MaxContextTokens = 128000,
            BatchSize = 16,
            Dimensions = 2048,
            Timeout = TimeSpan.FromSeconds(30)
        };

        var error = Assert.Throws<HelixException>(() => HelixConfiguration.Validate(config));
        Assert.Equal(HelixErrorKind.InvalidConfiguration, error.Kind);
    }

    private static Page PageOf(string text)
    {
        var block = Elements.create(ElementType.Paragraph, text, new BoundingBox { X = 0, Y = 0, Width = 10, Height = 10 }, 1, Elements.source("test"));
        block.Id = "p1-e1";
        block.ReadingOrder = 1;
        return new Page { Number = 1, Width = 600, Height = 800, Blocks = [block] };
    }

    private static string WriteTokenizer()
    {
        var path = Path.Combine(Path.GetTempPath(), "helix-bpe-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, """
            {
              "model": {
                "type": "BPE",
                "unk_token": "[UNK]",
                "vocab": { "[UNK]": 0, "h": 1, "e": 2, "l": 3, "o": 4, "he": 5, "ll": 6, "hell": 7, "hello": 8 },
                "merges": ["h e", "l l", "he ll", "hell o"]
              }
            }
            """);
        return path;
    }
}
