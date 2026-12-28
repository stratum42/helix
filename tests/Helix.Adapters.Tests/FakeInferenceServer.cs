using System.Net;
using System.Text;
using System.Text.Json;

namespace Helix.Adapters.Tests;

internal sealed class FakeInferenceServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Queue<Func<HttpListenerRequest, string, FakeHttpResponse>> _script = new();
    private int _requests;

    public FakeInferenceServer()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        BaseUrl = $"http://127.0.0.1:{port}/v1";
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Start();
        _ = Task.Run(Listen);
    }

    public string BaseUrl { get; }
    public int Requests => Volatile.Read(ref _requests);
    public List<string> Bodies { get; } = [];
    public int EmbeddingDimensions { get; set; } = 8;
    public int MaxEmbeddingBatch { get; set; } = int.MaxValue;
    public bool ShuffleEmbeddingIndices { get; set; }
    public bool IncludeUsage { get; set; } = true;
    public string VisionContent { get; set; } =
        """{"contract":"helix.vision.v2","modelVersion":"fake-1","blocks":[{"type":"paragraph","text":"TOTAL FROM MODEL","confidence":0.91,"box":[0.1,0.1,0.8,0.2]}]}""";

    public void Enqueue(int status, string body = "", string? retryAfter = null) =>
        _script.Enqueue((_, _) => new FakeHttpResponse(status, body, retryAfter));

    public void Enqueue(Func<HttpListenerRequest, string, FakeHttpResponse> handler) =>
        _script.Enqueue(handler);

    private async Task Listen()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var context = await _listener.GetContextAsync().ConfigureAwait(false);
                _ = Task.Run(() => Handle(context));
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                break;
            }
        }
    }

    private async Task Handle(HttpListenerContext context)
    {
        try
        {
            Interlocked.Increment(ref _requests);
            using var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding);
            var body = await reader.ReadToEndAsync().ConfigureAwait(false);
            lock (Bodies)
                Bodies.Add(body);

            FakeHttpResponse response;
            lock (_script)
            {
                response = _script.Count > 0
                    ? _script.Dequeue()(context.Request, body)
                    : DefaultResponse(context.Request, body);
            }

            context.Response.StatusCode = response.Status;
            if (!string.IsNullOrEmpty(response.RetryAfter))
                context.Response.Headers["Retry-After"] = response.RetryAfter;
            var output = Encoding.UTF8.GetBytes(response.Body);
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = output.Length;
            await context.Response.OutputStream.WriteAsync(output).ConfigureAwait(false);
            context.Response.Close();
        }
        catch (Exception ex) when (ex is IOException or HttpListenerException or ObjectDisposedException or OperationCanceledException)
        {
            context.Response.Abort();
        }
    }

    private FakeHttpResponse DefaultResponse(HttpListenerRequest request, string body)
    {
        var path = request.Url?.AbsolutePath ?? "";
        if (path.EndsWith("/embeddings", StringComparison.OrdinalIgnoreCase))
            return Embeddings(body);
        return new FakeHttpResponse(200, VisionPayload(), null);
    }

    private FakeHttpResponse Embeddings(string body)
    {
        using var document = JsonDocument.Parse(body);
        var input = document.RootElement.GetProperty("input");
        var count = input.GetArrayLength();
        if (count > MaxEmbeddingBatch)
        {
            return new FakeHttpResponse(
                413,
                """{"error":{"message":"batch size exceeds the maximum context length"}}""",
                null);
        }

        var dimensions = document.RootElement.TryGetProperty("dimensions", out var dim)
            ? dim.GetInt32()
            : EmbeddingDimensions;
        var items = new List<object>(count);
        for (var i = 0; i < count; i++)
        {
            var vector = new float[dimensions];
            for (var d = 0; d < dimensions; d++)
                vector[d] = (i + 1) * 0.01f + d * 0.001f;
            items.Add(new { index = i, embedding = vector });
        }
        if (ShuffleEmbeddingIndices)
            items.Reverse();

        var payload = new Dictionary<string, object?>
        {
            ["object"] = "list",
            ["data"] = items,
            ["model"] = "embed"
        };
        if (IncludeUsage)
            payload["usage"] = new { prompt_tokens = count * 3, total_tokens = count * 3 };
        return new FakeHttpResponse(200, JsonSerializer.Serialize(payload), null);
    }

    private string VisionPayload()
    {
        var payload = new Dictionary<string, object?>
        {
            ["id"] = "chatcmpl-test",
            ["choices"] = new[]
            {
                new { index = 0, message = new { role = "assistant", content = VisionContent }, finish_reason = "stop" }
            }
        };
        if (IncludeUsage)
            payload["usage"] = new { prompt_tokens = 11, completion_tokens = 7, total_tokens = 18 };
        return JsonSerializer.Serialize(payload);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Close();
        _cts.Dispose();
    }
}

internal sealed record FakeHttpResponse(int Status, string Body, string? RetryAfter);
