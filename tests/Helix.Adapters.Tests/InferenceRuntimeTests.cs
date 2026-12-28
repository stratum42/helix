using System.Collections.Immutable;
using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Inference;
using Helix.Adapters.Storage;
using Helix.Adapters.Vision;

namespace Helix.Adapters.Tests;

public class InferenceRuntimeTests
{
    [Fact]
    public async Task Vision_client_retries_server_error_then_succeeds()
    {
        using var server = new FakeInferenceServer();
        server.Enqueue(500, """{"error":"temporary"}""");
        await using var runtime = new InferenceRuntime();
        await using var session = runtime.CreateSession(Config(server, retryLimit: 2), store: null);
        using var client = session.CreateVisionClient(Vision(server, retryLimit: 2), "primary", null);

        var response = await client.SendAsync(SampleRequest(), CancellationToken.None);

        Assert.Contains(response.Blocks, b => b.Text.Contains("TOTAL FROM MODEL", StringComparison.Ordinal));
        Assert.Equal(2, server.Requests);
    }

    [Fact]
    public async Task Vision_client_does_not_retry_unauthorized()
    {
        using var server = new FakeInferenceServer();
        server.Enqueue(401, """{"error":"no"}""");
        await using var runtime = new InferenceRuntime();
        await using var session = runtime.CreateSession(Config(server, retryLimit: 3), store: null);
        using var client = session.CreateVisionClient(Vision(server, retryLimit: 3), "primary", null);

        var error = await Assert.ThrowsAsync<HelixException>(() => client.SendAsync(SampleRequest(), CancellationToken.None));
        Assert.Equal(HelixErrorKind.VisionEndpointFailure, error.Kind);
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task Circuit_opens_and_persists_across_sessions()
    {
        using var server = new FakeInferenceServer();
        for (var i = 0; i < 3; i++)
            server.Enqueue(500, """{"error":"down"}""");

        var config = Config(server, retryLimit: 0);
        config.Resilience = CopyResilience(config.Resilience, threshold: 2, openDuration: TimeSpan.FromSeconds(30));

        await using var runtime = new InferenceRuntime();
        await using (var first = runtime.CreateSession(config, store: null))
        {
            using var client = first.CreateVisionClient(Vision(server, retryLimit: 0), "primary", null);
            await Assert.ThrowsAsync<HelixException>(() => client.SendAsync(SampleRequest(), CancellationToken.None));
            await Assert.ThrowsAsync<HelixException>(() => client.SendAsync(SampleRequest(), CancellationToken.None));
        }

        var health = runtime.GetHealth();
        Assert.Contains(health.Endpoints, e => e.Circuit == CircuitState.Open && e.RecentFailures >= 2);

        await using var second = runtime.CreateSession(config, store: null);
        using var next = second.CreateVisionClient(Vision(server, retryLimit: 0), "primary", null);
        var open = await Assert.ThrowsAsync<HelixException>(() => next.SendAsync(SampleRequest(), CancellationToken.None));
        Assert.Equal(HelixErrorKind.CircuitOpen, open.Kind);
        Assert.Equal(2, server.Requests);
    }

    [Fact]
    public async Task Different_credentials_do_not_share_circuit_state()
    {
        using var server = new FakeInferenceServer();
        server.Enqueue(500, """{"error":"down"}""");

        var config = Config(server, retryLimit: 0);
        config.Resilience = CopyResilience(config.Resilience, threshold: 1, openDuration: TimeSpan.FromMinutes(1));

        await using var runtime = new InferenceRuntime();
        await using var session = runtime.CreateSession(config, store: null);
        var firstEndpoint = Vision(server, retryLimit: 0);
        firstEndpoint.ApiKey = "key-a";
        var secondEndpoint = Vision(server, retryLimit: 0);
        secondEndpoint.ApiKey = "key-b";

        using var first = session.CreateVisionClient(firstEndpoint, "primary", null);
        using var second = session.CreateVisionClient(secondEndpoint, "secondary", null);
        await Assert.ThrowsAsync<HelixException>(() => first.SendAsync(SampleRequest(), CancellationToken.None));
        var response = await second.SendAsync(SampleRequest(), CancellationToken.None);
        Assert.NotEmpty(response.Blocks);
        Assert.Equal(2, runtime.GetHealth().Endpoints.Count);
    }

    [Fact]
    public async Task Half_open_allows_a_single_probe()
    {
        using var server = new FakeInferenceServer();
        server.Enqueue(500, """{"error":"down"}""");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Enqueue((_, _) =>
        {
            entered.TrySetResult();
            gate.Task.Wait(TimeSpan.FromSeconds(5));
            return new FakeHttpResponse(200, "", null);
        });

        var config = Config(server, retryLimit: 0);
        config.Resilience = CopyResilience(config.Resilience, threshold: 1, openDuration: TimeSpan.FromMilliseconds(50));

        await using var runtime = new InferenceRuntime();
        await using var session = runtime.CreateSession(config, store: null);
        using var client = session.CreateVisionClient(Vision(server, retryLimit: 0), "primary", null);
        await Assert.ThrowsAsync<HelixException>(() => client.SendAsync(SampleRequest(), CancellationToken.None));
        await Task.Delay(80);

        var probe = client.SendAsync(SampleRequest(), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var blocked = await Assert.ThrowsAsync<HelixException>(() => client.SendAsync(SampleRequest(), CancellationToken.None));
        Assert.Equal(HelixErrorKind.CircuitOpen, blocked.Kind);
        gate.TrySetResult();
        await Assert.ThrowsAsync<HelixException>(() => probe);
    }

    [Fact]
    public async Task Retry_after_is_honored_up_to_max_delay()
    {
        using var server = new FakeInferenceServer();
        server.Enqueue(429, """{"error":"slow"}""", retryAfter: "5");
        var config = Config(server, retryLimit: 1);
        config.Resilience = CopyResilience(
            config.Resilience,
            initialDelay: TimeSpan.FromMilliseconds(10),
            maxDelay: TimeSpan.FromMilliseconds(80));

        await using var runtime = new InferenceRuntime();
        await using var session = runtime.CreateSession(config, store: null);
        using var client = session.CreateVisionClient(Vision(server, retryLimit: 1), "primary", null);
        var started = DateTime.UtcNow;
        var response = await client.SendAsync(SampleRequest(), CancellationToken.None);
        var elapsed = DateTime.UtcNow - started;
        Assert.NotEmpty(response.Blocks);
        Assert.True(elapsed >= TimeSpan.FromMilliseconds(70), $"Retry-After cap was not applied; elapsed {elapsed}.");
        Assert.True(elapsed < TimeSpan.FromSeconds(2), $"Retry-After exceeded the configured maximum; elapsed {elapsed}.");
    }

    [Fact]
    public async Task Telemetry_is_stored_and_callback_failures_are_counted()
    {
        using var server = new FakeInferenceServer();
        var directory = Path.Combine(Path.GetTempPath(), "helix-inference-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var settings = StorageSettings.Default;
        settings.Directory = directory;
        await using var store = await RecordStore.CreateAsync(settings, CancellationToken.None);
        try
        {
            var seen = 0;
            var config = Config(server, retryLimit: 0);
            config.InferenceTelemetry = _ =>
            {
                Interlocked.Increment(ref seen);
                throw new InvalidOperationException("callback failed");
            };

            await using var runtime = new InferenceRuntime();
            await using var session = runtime.CreateSession(config, store);
            using var client = session.CreateVisionClient(Vision(server, retryLimit: 0), "primary", null);
            var response = await client.SendAsync(SampleRequest(), CancellationToken.None);
            Assert.NotEmpty(response.Blocks);
            Assert.Equal(1, seen);
            Assert.Equal(1, session.CallbackFailures);

            var records = await store.ReadAllAsync("telemetry/", StoreJson.Default.InferenceTelemetry, CancellationToken.None);
            Assert.Single(records);
            Assert.Equal("primary", records[0].Endpoint);
            Assert.Equal(11, records[0].InputTokens);
            Assert.Equal(7, records[0].OutputTokens);
            Assert.DoesNotContain("test-key", records[0].Error ?? "", StringComparison.Ordinal);
        }
        finally
        {
            await store.DisposeAsync();
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Completed_response_is_reused_without_calling_the_endpoint()
    {
        using var server = new FakeInferenceServer();
        var directory = Path.Combine(Path.GetTempPath(), "helix-inference-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var settings = StorageSettings.Default;
        settings.Directory = directory;
        await using var store = await RecordStore.CreateAsync(settings, CancellationToken.None);
        try
        {
            await using var runtime = new InferenceRuntime();
            await using var session = runtime.CreateSession(Config(server, retryLimit: 0), store);
            var calls = 0;
            var first = await session.ExecuteCachedAsync(
                "req-1",
                "payload",
                StoreJson.Default.String,
                StoreJson.Default.String,
                _ =>
                {
                    calls++;
                    return Task.FromResult("stored-response");
                });
            var second = await session.ExecuteCachedAsync(
                "req-1",
                "payload",
                StoreJson.Default.String,
                StoreJson.Default.String,
                _ =>
                {
                    calls++;
                    return Task.FromResult("should-not-run");
                });

            Assert.Equal("stored-response", first);
            Assert.Equal("stored-response", second);
            Assert.Equal(1, calls);
            Assert.Equal(0, server.Requests);
        }
        finally
        {
            await store.DisposeAsync();
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Vision_response_is_reused_from_the_store()
    {
        using var server = new FakeInferenceServer();
        var directory = Path.Combine(Path.GetTempPath(), "helix-inference-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var settings = StorageSettings.Default;
        settings.Directory = directory;
        await using var store = await RecordStore.CreateAsync(settings, CancellationToken.None);
        try
        {
            await using var runtime = new InferenceRuntime();
            await using var session = runtime.CreateSession(Config(server, retryLimit: 0), store);
            using var client = session.CreateVisionClient(Vision(server, retryLimit: 0), "primary", null);
            var first = await client.SendAsync(SampleRequest(), CancellationToken.None);
            var second = await client.SendAsync(SampleRequest(), CancellationToken.None);
            Assert.Equal(first.Interpretation, second.Interpretation);
            Assert.Equal(1, server.Requests);
        }
        finally
        {
            await store.DisposeAsync();
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Embeddings_validate_order_dimensions_and_finite_values()
    {
        using var server = new FakeInferenceServer { EmbeddingDimensions = 256, ShuffleEmbeddingIndices = true };
        var config = Config(server, retryLimit: 0);
        config.Embeddings = Embedding(server, 256);
        await using var runtime = new InferenceRuntime();
        await using var session = runtime.CreateSession(config, store: null);
        var client = session.CreateEmbeddingClient();

        var vectors = await client.EmbedAsync(["alpha", "beta"], CancellationToken.None);
        Assert.Equal(2, vectors.Length);
        Assert.Equal(256, vectors[0].Length);
        Assert.Equal(256, vectors[1].Length);
        Assert.True(vectors[0][0] < vectors[1][0]);
    }

    [Fact]
    public async Task Embeddings_reject_wrong_dimension()
    {
        using var server = new FakeInferenceServer { EmbeddingDimensions = 8 };
        server.Enqueue((_, _) =>
        {
            var vector = new float[8];
            var payload = new { data = new[] { new { index = 0, embedding = vector } } };
            return new FakeHttpResponse(200, System.Text.Json.JsonSerializer.Serialize(payload), null);
        });
        var config = Config(server, retryLimit: 0);
        config.Embeddings = Embedding(server, 256);
        await using var runtime = new InferenceRuntime();
        await using var session = runtime.CreateSession(config, store: null);
        var client = session.CreateEmbeddingClient();
        var error = await Assert.ThrowsAsync<HelixException>(() => client.EmbedAsync(["alpha"], CancellationToken.None));
        Assert.Equal(HelixErrorKind.EmbeddingEndpointFailure, error.Kind);
    }

    [Fact]
    public async Task Embeddings_split_batch_when_endpoint_rejects_size()
    {
        using var server = new FakeInferenceServer { EmbeddingDimensions = 256, MaxEmbeddingBatch = 1 };
        var config = Config(server, retryLimit: 0);
        config.Embeddings = Embedding(server, 256);
        await using var runtime = new InferenceRuntime();
        await using var session = runtime.CreateSession(config, store: null);
        var client = session.CreateEmbeddingClient();

        var vectors = await client.EmbedAsync(["one", "two", "three"], CancellationToken.None);
        Assert.Equal(3, vectors.Length);
        Assert.All(vectors, v => Assert.Equal(256, v.Length));
        Assert.True(server.Requests >= 3);
    }

    [Fact]
    public async Task Invalid_embedding_dimensions_are_rejected()
    {
        using var server = new FakeInferenceServer();
        var config = Config(server, retryLimit: 0);
        config.Embeddings = Embedding(server, 333);
        await using var runtime = new InferenceRuntime();
        await using var session = runtime.CreateSession(config, store: null);
        var error = Assert.Throws<HelixException>(() => session.CreateEmbeddingClient());
        Assert.Equal(HelixErrorKind.InvalidConfiguration, error.Kind);
    }

    [Fact]
    public async Task Vision_factory_still_creates_a_working_client()
    {
        using var server = new FakeInferenceServer();
        using var client = VisionClientFactory.Create(Vision(server, retryLimit: 0), null);
        var response = await client.SendAsync(SampleRequest(), CancellationToken.None);
        Assert.Contains(response.Blocks, b => b.Text.Contains("TOTAL FROM MODEL", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Vision_and_embedding_use_separate_concurrency_gates()
    {
        using var visionServer = new FakeInferenceServer();
        using var embedServer = new FakeInferenceServer { EmbeddingDimensions = 256 };
        var visionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseVision = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        visionServer.Enqueue((_, _) =>
        {
            visionStarted.TrySetResult();
            releaseVision.Task.Wait(TimeSpan.FromSeconds(5));
            return new FakeHttpResponse(200, VisionJson(), null);
        });

        var config = Config(visionServer, retryLimit: 0);
        config.MaxDegreeOfParallelism = 1;
        config.Embeddings = Embedding(embedServer, 256);
        await using var runtime = new InferenceRuntime();
        await using var session = runtime.CreateSession(config, store: null);
        using var vision = session.CreateVisionClient(Vision(visionServer, retryLimit: 0), "primary", null);
        var embeddings = session.CreateEmbeddingClient();

        var visionCall = vision.SendAsync(SampleRequest(), CancellationToken.None);
        await visionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var vectors = await embeddings.EmbedAsync(["overlap"], CancellationToken.None);
        Assert.Single(vectors);
        releaseVision.TrySetResult();
        var response = await visionCall;
        Assert.NotEmpty(response.Blocks);
    }

    private static ResilienceSettings CopyResilience(
        ResilienceSettings source,
        int? retryLimit = null,
        TimeSpan? initialDelay = null,
        TimeSpan? maxDelay = null,
        int? threshold = null,
        TimeSpan? openDuration = null) => new()
    {
        RetryLimit = retryLimit ?? source.RetryLimit,
        InitialRetryDelay = initialDelay ?? source.InitialRetryDelay,
        MaxRetryDelay = maxDelay ?? source.MaxRetryDelay,
        CircuitFailureThreshold = threshold ?? source.CircuitFailureThreshold,
        CircuitOpenDuration = openDuration ?? source.CircuitOpenDuration,
        RecoveryAttempts = source.RecoveryAttempts,
        ExtractionDeadline = source.ExtractionDeadline
    };

    private static HelixConfiguration Config(FakeInferenceServer server, int retryLimit)
    {
        var config = HelixConfiguration.Default;
        config.PrimaryVision = Vision(server, retryLimit);
        config.MaxDegreeOfParallelism = 4;
        config.Resilience = CopyResilience(
            ResilienceSettings.Default,
            retryLimit: retryLimit,
            initialDelay: TimeSpan.FromMilliseconds(10),
            maxDelay: TimeSpan.FromMilliseconds(40),
            threshold: 5,
            openDuration: TimeSpan.FromSeconds(30));
        return config;
    }

    private static VisionEndpoint Vision(FakeInferenceServer server, int retryLimit) => new()
    {
        BaseUrl = server.BaseUrl,
        ApiKey = "test-key",
        Model = "local-vision",
        Image = VisionImageSettings.Default,
        Timeout = TimeSpan.FromSeconds(10),
        RetryLimit = retryLimit
    };

    private static EmbeddingEndpoint Embedding(FakeInferenceServer server, int dimensions) => new()
    {
        BaseUrl = server.BaseUrl,
        ApiKey = "embed-key",
        Model = "local-embed",
        Dimensions = dimensions,
        MaxContextTokens = 128000,
        BatchSize = 16,
        Timeout = TimeSpan.FromSeconds(10)
    };

    private static VisionRequest SampleRequest() =>
        new(
            VisionRequestKind.Transcription,
            new EncodedImage(TinyPng(), "image/png", 1, 1),
            ImmutableArray<string>.Empty);

    private static byte[] TinyPng() =>
        Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static string VisionJson()
    {
        var content = """{"contract":"helix.vision.v2","modelVersion":"fake-1","blocks":[{"type":"paragraph","text":"TOTAL FROM MODEL","confidence":0.91,"box":[0.1,0.1,0.8,0.2]}]}""";
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content } } },
            usage = new { prompt_tokens = 11, completion_tokens = 7 }
        });
    }
}
