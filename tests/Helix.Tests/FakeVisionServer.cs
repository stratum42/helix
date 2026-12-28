using System.Net;
using System.Text;
using System.Text.Json;
using Helix;
using SkiaSharp;

namespace Helix.Tests;

internal sealed class FakeVisionServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private int _requests;

    public string BaseUrl { get; }
    public bool Fail { get; set; }
    public int LastImageBytes { get; private set; }
    public int LastWidth { get; private set; }
    public int Requests => Volatile.Read(ref _requests);
    public string Content { get; set; } =
        """{"contract":"helix.vision.v2","modelVersion":"fake-1","blocks":[{"type":"paragraph","text":"TOTAL FROM MODEL","confidence":0.91,"box":[0.1,0.1,0.8,0.2]}]}""";
    public Func<int, CancellationToken, Task>? BeforeResponse { get; set; }

    public FakeVisionServer()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        BaseUrl = $"http://127.0.0.1:{port}/v1";
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Start();
        _ = Task.Run(Listen);
    }

    public VisionEndpoint Endpoint() => new()
    {
        BaseUrl = BaseUrl,
        ApiKey = "test-key",
        Model = "local-vision",
        Image = VisionImageSettings.Default,
        Timeout = TimeSpan.FromSeconds(30),
        RetryLimit = 0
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
            var number = Interlocked.Increment(ref _requests);
            using var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding);
            var body = await reader.ReadToEndAsync().ConfigureAwait(false);
            LastImageBytes = body.Length;
            using (var document = JsonDocument.Parse(body))
            {
                foreach (var message in document.RootElement.GetProperty("messages").EnumerateArray())
                {
                    if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                        continue;
                    foreach (var part in content.EnumerateArray())
                    {
                        if (!part.TryGetProperty("image_url", out var imageUrl)) continue;
                        var url = imageUrl.GetProperty("url").GetString()!;
                        var bytes = Convert.FromBase64String(url[(url.IndexOf(',') + 1)..]);
                        using var codec = SKCodec.Create(new MemoryStream(bytes));
                        LastWidth = codec?.Info.Width ?? 0;
                    }
                }
            }

            if (BeforeResponse is not null)
                await BeforeResponse(number, _cts.Token).ConfigureAwait(false);

            if (Fail)
            {
                context.Response.StatusCode = 500;
                context.Response.Close();
                return;
            }

            var payload = JsonSerializer.Serialize(new
            {
                id = "chatcmpl-test",
                @object = "chat.completion",
                choices = new[]
                {
                    new
                    {
                        index = 0,
                        message = new { role = "assistant", content = Content },
                        finish_reason = "stop"
                    }
                }
            });
            var output = Encoding.UTF8.GetBytes(payload);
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

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Close();
        _cts.Dispose();
    }
}
