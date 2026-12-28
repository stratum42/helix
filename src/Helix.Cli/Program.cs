using Helix;

if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine("Usage: helix <document.docx|document.pdf> [--vision-url URL --vision-model MODEL --vision-key KEY]");
    Console.WriteLine("Extracts structured content and prints blocks, or a typed error.");
    return 0;
}

var path = args[0];
var config = HelixConfiguration.Default;
for (var i = 1; i < args.Length; i++)
{
    if (args[i] == "--vision-url" && i + 1 < args.Length) config.PrimaryVision = Ensure(config).WithUrl(args[++i]);
    else if (args[i] == "--vision-model" && i + 1 < args.Length) config.PrimaryVision = Ensure(config).WithModel(args[++i]);
    else if (args[i] == "--vision-key" && i + 1 < args.Length) config.PrimaryVision = Ensure(config).WithKey(args[++i]);
    else if (args[i] == "--figures") config.InterpretFigures = true;
    else if (args[i] == "--handwriting") config.ContainsHandwriting = true;
}

var extractor = new HelixExtractor();
var result = await extractor.ExtractAsync(path, config);
if (!result.Succeeded)
{
    Console.Error.WriteLine($"{result.Error.Kind}: {result.Error.Message}");
    return 2;
}

Console.WriteLine($"format={result.Document.Format} pages={result.Document.Pages.Length}");
foreach (var page in result.Document.Pages)
{
    Console.WriteLine($"page {page.Number}");
    foreach (var block in page.Blocks.OrderBy(b => b.ReadingOrder))
    {
        Console.WriteLine($"  [{block.ReadingOrder}] {block.Kind} conf={block.Confidence:0.00} {block.Text}");
    }
}
return 0;

static VisionEndpoint Ensure(HelixConfiguration config) =>
    config.PrimaryVision ?? new VisionEndpoint { Image = VisionImageSettings.Default, Timeout = TimeSpan.FromSeconds(60), RetryLimit = 2 };

static class EndpointExtensions
{
    public static VisionEndpoint WithUrl(this VisionEndpoint endpoint, string url) { endpoint.BaseUrl = url; return endpoint; }
    public static VisionEndpoint WithModel(this VisionEndpoint endpoint, string model) { endpoint.Model = model; return endpoint; }
    public static VisionEndpoint WithKey(this VisionEndpoint endpoint, string key) { endpoint.ApiKey = key; return endpoint; }
}
