using System.Text;
using Helix;

namespace Helix.Tests;

public class ConfigurationTests
{
    [Fact]
    public void Load_reads_example_file_and_environment_keys()
    {
        using var keys = new EnvScope(
            ("HELIX_VISION_KEY", "vision-secret"),
            ("HELIX_SECONDARY_VISION_KEY", "secondary-secret"),
            ("HELIX_EMBEDDING_KEY", "embed-secret"));

        var config = HelixConfiguration.Load(ExamplePath());
        Assert.Equal("https://vision.example.internal/v1", config.PrimaryVision.BaseUrl);
        Assert.Equal("vision-secret", config.PrimaryVision.ApiKey);
        Assert.Equal("HELIX_VISION_KEY", config.PrimaryVision.ApiKeyEnvironmentVariable);
        Assert.Equal(2048, config.Embeddings.Dimensions);
        Assert.Equal(128000, config.Embeddings.MaxContextTokens);
        Assert.Equal(".helix", config.Storage.Directory);
        Assert.Equal(TimeSpan.FromMinutes(10), config.Resilience.ExtractionDeadline);
        Assert.Equal(new[] { "en" }, config.Languages);
        Assert.Equal(4, config.MaxDegreeOfParallelism);
    }

    [Fact]
    public async Task LoadAsync_and_stream_load_match_file_load()
    {
        using var keys = new EnvScope(("HELIX_VISION_KEY", "vision-secret"));
        var path = WriteTemp("""
            {
              "primaryVision": {
                "baseUrl": "https://vision.example.internal/v1",
                "apiKeyEnvironmentVariable": "HELIX_VISION_KEY",
                "model": "document-vision"
              },
              "maxDegreeOfParallelism": 3
            }
            """);

        var fromFile = HelixConfiguration.Load(path);
        var fromAsync = await HelixConfiguration.LoadAsync(path, CancellationToken.None);
        await using var stream = File.OpenRead(path);
        var fromStream = HelixConfiguration.Load(stream);
        await using var asyncStream = File.OpenRead(path);
        var fromStreamAsync = await HelixConfiguration.LoadAsync(asyncStream, CancellationToken.None);

        Assert.Equal(fromFile.PrimaryVision.ApiKey, fromAsync.PrimaryVision.ApiKey);
        Assert.Equal(3, fromStream.MaxDegreeOfParallelism);
        Assert.Equal(3, fromStreamAsync.MaxDegreeOfParallelism);
        Assert.Equal("vision-secret", fromStream.PrimaryVision.ApiKey);
    }

    [Fact]
    public void Load_keeps_defaults_for_omitted_properties_and_allows_overrides()
    {
        var path = WriteTemp("""{ "rasterizationDpi": 300 }""");
        var config = HelixConfiguration.Load(path);
        Assert.Equal(300, config.RasterizationDpi);
        Assert.Equal(HelixConfiguration.Default.MaxPages, config.MaxPages);
        Assert.True(config.ProgrammaticOcrEnabled);
        Assert.True(config.TesseractEnabled);
        Assert.Null(config.PrimaryVision);

        config.RasterizationDpi = 150;
        config.MaxDegreeOfParallelism = 1;
        Assert.Equal(150, config.RasterizationDpi);
        Assert.Equal(1, config.MaxDegreeOfParallelism);
    }

    [Fact]
    public void Inline_api_key_is_accepted()
    {
        var path = WriteTemp("""
            {
              "primaryVision": {
                "baseUrl": "http://127.0.0.1:9/v1",
                "apiKey": "inline-secret",
                "model": "local-vision"
              }
            }
            """);
        var config = HelixConfiguration.Load(path);
        Assert.Equal("inline-secret", config.PrimaryVision.ApiKey);
    }

    [Fact]
    public void Unknown_property_is_invalid_configuration()
    {
        var path = WriteTemp("""{ "notASetting": true }""");
        var error = Assert.Throws<HelixException>(() => HelixConfiguration.Load(path));
        Assert.Equal(HelixErrorKind.InvalidConfiguration, error.Kind);
        Assert.Contains("unknown property", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Invalid_dimensions_are_rejected()
    {
        var path = WriteTemp("""
            {
              "embeddings": {
                "baseUrl": "https://embed.example.internal/v1",
                "model": "document-embed",
                "dimensions": 333
              }
            }
            """);
        var error = Assert.Throws<HelixException>(() => HelixConfiguration.Load(path));
        Assert.Equal(HelixErrorKind.InvalidConfiguration, error.Kind);
        Assert.Contains("dimensions", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Invalid_url_is_rejected()
    {
        var path = WriteTemp("""
            {
              "primaryVision": {
                "baseUrl": "ftp://vision.example.internal/v1",
                "model": "document-vision"
              }
            }
            """);
        var error = Assert.Throws<HelixException>(() => HelixConfiguration.Load(path));
        Assert.Equal(HelixErrorKind.InvalidConfiguration, error.Kind);
        Assert.Contains("HTTP", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Both_api_key_sources_are_rejected()
    {
        var path = WriteTemp("""
            {
              "primaryVision": {
                "baseUrl": "https://vision.example.internal/v1",
                "apiKey": "inline-secret",
                "apiKeyEnvironmentVariable": "HELIX_VISION_KEY",
                "model": "document-vision"
              }
            }
            """);
        var error = Assert.Throws<HelixException>(() => HelixConfiguration.Load(path));
        Assert.Equal(HelixErrorKind.InvalidConfiguration, error.Kind);
        Assert.DoesNotContain("inline-secret", error.Message);
    }

    [Fact]
    public void Missing_environment_variable_does_not_leak_secrets()
    {
        using var keys = new EnvScope(("HELIX_VISION_KEY", null));
        var path = WriteTemp("""
            {
              "primaryVision": {
                "baseUrl": "https://vision.example.internal/v1",
                "apiKeyEnvironmentVariable": "HELIX_VISION_KEY",
                "model": "document-vision"
              }
            }
            """);
        var error = Assert.Throws<HelixException>(() => HelixConfiguration.Load(path));
        Assert.Equal(HelixErrorKind.InvalidConfiguration, error.Kind);
        Assert.Contains("HELIX_VISION_KEY", error.Message);
        Assert.DoesNotContain("vision-secret", error.ToString());
    }

    [Fact]
    public void Oversized_configuration_file_is_rejected()
    {
        var path = Path.Combine(Path.GetTempPath(), "helix-config-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes("{ \"rasterizationDpi\": 200 }" + new string(' ', HelixConfiguration.MaxFileBytes)));
        try
        {
            var error = Assert.Throws<HelixException>(() => HelixConfiguration.Load(path));
            Assert.Equal(HelixErrorKind.InvalidConfiguration, error.Kind);
            Assert.Contains("1 MiB", error.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Error_messages_do_not_include_inline_secrets_from_invalid_json()
    {
        var path = WriteTemp("""{ "primaryVision": { "apiKey": "super-secret-value", """);
        var error = Assert.Throws<HelixException>(() => HelixConfiguration.Load(path));
        Assert.Equal(HelixErrorKind.InvalidConfiguration, error.Kind);
        Assert.DoesNotContain("super-secret-value", error.Message);
        Assert.DoesNotContain("super-secret-value", error.ToString());
    }

    [Fact]
    public async Task Extraction_rejects_invalid_embedding_dimensions()
    {
        var extractor = new HelixExtractor();
        using var stream = new MemoryStream(FixtureFactory.SimpleDocx());
        var config = HelixConfiguration.Default;
        config.Embeddings = new EmbeddingEndpoint
        {
            BaseUrl = "https://embed.example.internal/v1",
            Model = "document-embed",
            Dimensions = 128,
            MaxContextTokens = 128000,
            BatchSize = 16,
            Timeout = TimeSpan.FromSeconds(30)
        };
        var result = await extractor.ExtractAsync(stream, config);
        Assert.False(result.Succeeded);
        Assert.Equal(HelixErrorKind.InvalidConfiguration, result.Error.Kind);
    }

    [Fact]
    public async Task Extraction_rejects_invalid_storage_quota()
    {
        var extractor = new HelixExtractor();
        using var stream = new MemoryStream(FixtureFactory.SimpleDocx());
        var config = HelixConfiguration.Default;
        config.Storage = new StorageSettings
        {
            Directory = Path.GetTempPath(),
            MaxDiskBytes = 0,
            RetainAfterSuccess = false,
            RetentionPeriod = TimeSpan.FromDays(1)
        };
        var result = await extractor.ExtractAsync(stream, config);
        Assert.False(result.Succeeded);
        Assert.Equal(HelixErrorKind.InvalidConfiguration, result.Error.Kind);
    }

    [Fact]
    public void Programmatic_environment_variable_is_resolved_at_validation()
    {
        using var keys = new EnvScope(("HELIX_VISION_KEY", "runtime-secret"));
        var config = HelixConfiguration.Default;
        config.PrimaryVision = new VisionEndpoint
        {
            BaseUrl = "https://vision.example.internal/v1",
            ApiKeyEnvironmentVariable = "HELIX_VISION_KEY",
            Model = "document-vision",
            Image = VisionImageSettings.Default,
            Timeout = TimeSpan.FromSeconds(30),
            RetryLimit = 1
        };
        var validated = HelixConfiguration.Validate(config);
        Assert.Equal("runtime-secret", validated.PrimaryVision.ApiKey);
        Assert.Null(config.PrimaryVision.ApiKey);
    }

    private static string ExamplePath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "helix.example.json");
            if (File.Exists(candidate))
                return candidate;
            directory = directory.Parent;
        }

        throw new FileNotFoundException("helix.example.json was not found.");
    }

    private static string WriteTemp(string json)
    {
        var path = Path.Combine(Path.GetTempPath(), "helix-config-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        return path;
    }

    private sealed class EnvScope : IDisposable
    {
        private readonly (string Name, string? Previous)[] _previous;

        public EnvScope(params (string Name, string? Value)[] values)
        {
            _previous = values.Select(value => (value.Name, Environment.GetEnvironmentVariable(value.Name))).ToArray();
            foreach (var (name, value) in values)
                Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose()
        {
            foreach (var (name, previous) in _previous)
                Environment.SetEnvironmentVariable(name, previous);
        }
    }
}
