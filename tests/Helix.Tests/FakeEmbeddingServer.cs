using System.Net;
using System.Text;
using System.Text.Json;

namespace Helix.Tests;

internal sealed class FakeEmbeddingServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private int _requests;

    public FakeEmbeddingServer()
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
    public List<string[]> Batches { get; } = [];

    public EmbeddingEndpoint Endpoint(int dimensions) => new()
    {
        BaseUrl = BaseUrl,
        ApiKey = "test-key",
        Model = "local-embed",
        Dimensions = dimensions,
        MaxContextTokens = 128000,
        BatchSize = 16,
        Timeout = TimeSpan.FromSeconds(30)
    };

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
            using var document = JsonDocument.Parse(body);
            var dimensions = document.RootElement.GetProperty("dimensions").GetInt32();
            var inputs = document.RootElement.GetProperty("input").EnumerateArray().Select(item => item.GetString() ?? "").ToArray();
            lock (Batches) Batches.Add(inputs);

            var data = inputs.Select((text, index) => new
            {
                index,
                embedding = Enumerable.Range(0, dimensions).Select(i => (float)((text.Length + i) % 17) / 17f).ToArray()
            }).ToArray();
            var payload = JsonSerializer.Serialize(new { data, model = "local-embed", usage = new { prompt_tokens = inputs.Sum(text => text.Length), total_tokens = inputs.Sum(text => text.Length) } });
            var output = Encoding.UTF8.GetBytes(payload);
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = output.Length;
            await context.Response.OutputStream.WriteAsync(output).ConfigureAwait(false);
            context.Response.Close();
        }
        catch (Exception ex) when (ex is IOException or HttpListenerException or ObjectDisposedException or OperationCanceledException or JsonException)
        {
            context.Response.Abort();
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Close();
        _cts.Dispose();
    }
}
