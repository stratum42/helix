using System.Diagnostics;
using System.Net;
using Helix;
using Helix.Adapters.Imaging;
using Helix.Adapters.Runtime;
using Helix.Tests;

var png = ImageFixtures.Encode(SkiaSharp.SKEncodedImageFormat.Png, 1280, 960);
var config = HelixConfiguration.Default;
config.MaxPagePixels = 2_000_000;

foreach (var kind in new[] { PixelKernelKind.Scalar, PixelKernels.Select().Kind })
{
    var kernels = PixelKernels.Get(kind);
    using var pool = new BufferPool();
    using var runtime = new ExecutionRuntime(1, config.MaxMemoryBytes, CancellationToken.None);
    using var image = RasterCodec.Decode(png, new Helix.Adapters.Contracts.SecurityBudget(config), runtime);
    var gray = new byte[image.Width * image.Height];
    var before = GC.GetAllocatedBytesForCurrentThread();
    var watch = Stopwatch.StartNew();
    const int iterations = 40;
    for (var i = 0; i < iterations; i++)
        kernels.Luminance(image.Pixels, gray);
    watch.Stop();
    var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    Console.WriteLine($"luminance {kind}: {watch.Elapsed.TotalMilliseconds / iterations:0.000} ms/image, {allocated / iterations} bytes/iteration");
}

foreach (var parallelism in new[] { 1, Math.Max(1, Environment.ProcessorCount) })
{
    using var server = new BenchVisionServer();
    var extraction = HelixConfiguration.Default;
    extraction.ProgrammaticOcrEnabled = false;
    extraction.TesseractEnabled = false;
    extraction.Languages = ["en"];
    extraction.DetectHandwriting = false;
    extraction.MaxDegreeOfParallelism = parallelism;
    extraction.PrimaryVision = new VisionEndpoint
    {
        BaseUrl = server.BaseUrl,
        ApiKey = "bench",
        Model = "bench",
        Image = VisionImageSettings.Default,
        Timeout = TimeSpan.FromSeconds(30),
        RetryLimit = 0
    };
    var pages = Enumerable.Range(1, 4)
        .Select(i => new PageImage { PageNumber = i, Bytes = ImageFixtures.Encode(SkiaSharp.SKEncodedImageFormat.Png, 320, 200), MediaType = "image/png" })
        .ToArray();
    var before = GC.GetTotalAllocatedBytes(true);
    var watch = Stopwatch.StartNew();
    var result = await new HelixExtractor().ExtractAsync(pages, extraction);
    watch.Stop();
    var allocated = GC.GetTotalAllocatedBytes(true) - before;
    Console.WriteLine($"extract parallelism={parallelism}: success={result.Succeeded} {watch.Elapsed.TotalMilliseconds:0.0} ms, allocated {allocated} bytes");
}

internal sealed class BenchVisionServer : IDisposable
{
    private readonly HttpListener _listener = new();
    public string BaseUrl { get; }

    public BenchVisionServer()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        BaseUrl = $"http://127.0.0.1:{port}/v1";
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Start();
        _ = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch { return; }
                _ = Task.Run(async () =>
                {
                    await context.Request.InputStream.CopyToAsync(Stream.Null);
                    var content = """{"contract":"helix.vision.v2","blocks":[{"type":"paragraph","text":"bench","confidence":0.9,"box":[0.1,0.1,0.4,0.2]}]}""";
                    var body = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        choices = new[] { new { message = new { content } } }
                    });
                    var bytes = System.Text.Encoding.UTF8.GetBytes(body);
                    context.Response.ContentType = "application/json";
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                });
            }
        });
    }

    public void Dispose() => _listener.Close();
}
