using System.Net;
using System.Text;
using System.Text.Json;

namespace Helix.Fuzz;

internal sealed class FuzzVisionServer : IDisposable
{
    private readonly HttpListener _listener = new();

    public FuzzVisionServer()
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

    private async Task Listen()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await context.Request.InputStream.CopyToAsync(Stream.Null);
                    var content = """{"contract":"helix.vision.v2","modelVersion":"fuzz","blocks":[{"type":"paragraph","text":"Recognized text","confidence":0.9,"box":[0.1,0.1,0.5,0.2]}]}""";
                    var body = JsonSerializer.Serialize(new
                    {
                        id = "fuzz",
                        @object = "chat.completion",
                        choices = new[] { new { index = 0, message = new { role = "assistant", content }, finish_reason = "stop" } }
                    });
                    var bytes = Encoding.UTF8.GetBytes(body);
                    context.Response.ContentType = "application/json";
                    context.Response.ContentLength64 = bytes.Length;
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                }
                catch (Exception ex) when (ex is IOException or HttpListenerException or ObjectDisposedException)
                {
                    context.Response.Abort();
                }
            });
        }
    }

    public void Dispose() => _listener.Close();
}
