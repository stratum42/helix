using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;
using Helix;

if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine("""
        Usage: helix <document> [options]
          Supported formats: DOCX, PDF, JPEG, PNG, TIFF, SVG, EML
          --config PATH             Load settings from helix.json
          --vision-url URL          OpenAI-compatible primary vision endpoint
          --vision-model MODEL      Vision model name
          --vision-key KEY          Vision API key (or HELIX_VISION_KEY)
          --profile auto|photo|screenshot
          --languages en,fr,...     Language codes; inferred when omitted
          --parallel N              Maximum CPU parallelism
          --figures                 Interpret figures with the vision endpoint
          --include-images          Include encoded figure images in JSON output
          --handwriting             Force handwriting recognition
          --json                    Write the complete document as JSON
          --trace                   Write execution diagnostics to standard error
        Command-line options override values loaded from --config.
        """);
    return 0;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

HelixConfiguration config;
try
{
    config = await LoadConfigurationAsync(args, cancellation.Token);
}
catch (Exception ex) when (ex is HelixException or ArgumentException)
{
    Console.Error.WriteLine(ex is HelixException helix ? $"{helix.Kind}: {helix.Message}" : ex.Message);
    return 1;
}

var json = false;

VisionEndpoint Endpoint() =>
    config.PrimaryVision ??= new VisionEndpoint
    {
        BaseUrl = "",
        ApiKey = Environment.GetEnvironmentVariable("HELIX_VISION_KEY") ?? "",
        Model = "",
        Image = VisionImageSettings.Default,
        Timeout = TimeSpan.FromSeconds(60),
        RetryLimit = 2
    };

var profiles = new Dictionary<string, ImageProfile>(StringComparer.OrdinalIgnoreCase)
{
    ["auto"] = ImageProfile.Auto,
    ["photo"] = ImageProfile.Photo,
    ["screenshot"] = ImageProfile.Screenshot
}.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

var valued = new Dictionary<string, Action<string>>
{
    ["--vision-url"] = value => Endpoint().BaseUrl = value,
    ["--vision-model"] = value => Endpoint().Model = value,
    ["--vision-key"] = value => Endpoint().ApiKey = value,
    ["--profile"] = value => config.ImageProfile = profiles.TryGetValue(value, out var profile)
        ? profile : throw new ArgumentException($"Unknown image profile '{value}'."),
    ["--languages"] = value => config.Languages = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
    ["--parallel"] = value => config.MaxDegreeOfParallelism = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture),
    ["--config"] = _ => { }
}.ToFrozenDictionary();

var flags = new Dictionary<string, Action>
{
    ["--figures"] = () => config.InterpretFigures = true,
    ["--include-images"] = () => config.IncludeFigureImages = true,
    ["--handwriting"] = () => config.ContainsHandwriting = true,
    ["--json"] = () => json = true,
    ["--trace"] = () => config.Trace = trace =>
        Console.Error.WriteLine($"{trace.Stage} page={trace.PageNumber} queue={trace.QueueMilliseconds:0.00}ms duration={trace.DurationMilliseconds:0.00}ms cpu={trace.ActiveCpuWorkers}")
}.ToFrozenDictionary();

try
{
    for (var i = 1; i < args.Length; i++)
    {
        if (flags.TryGetValue(args[i], out var flag))
            flag();
        else if (valued.TryGetValue(args[i], out var option))
        {
            if (++i >= args.Length)
                throw new ArgumentException($"Option '{args[i - 1]}' requires a value.");
            option(args[i]);
        }
        else
            throw new ArgumentException($"Unknown option '{args[i]}'.");
    }

    if (config.PrimaryVision is not null && string.IsNullOrWhiteSpace(config.PrimaryVision.ApiKey))
        config.PrimaryVision.ApiKey = Environment.GetEnvironmentVariable("HELIX_VISION_KEY") ?? config.PrimaryVision.ApiKey;
}
catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

var result = await new HelixExtractor().ExtractAsync(args[0], config, cancellation.Token);
if (!result.Succeeded)
{
    Console.Error.WriteLine($"{result.Error.Kind}: {result.Error.Message}");
    return 2;
}

if (json)
{
    var options = new JsonSerializerOptions
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };
    Console.WriteLine(JsonSerializer.Serialize(result.Document, options));
    return 0;
}

Console.WriteLine($"format={result.Document.Format} pages={result.Document.Pages.Length}");
foreach (var page in result.Document.Pages)
{
    Console.WriteLine($"page {page.Number}");
    foreach (var block in page.Blocks)
        Print(block, 1);
}
return 0;

static async Task<HelixConfiguration> LoadConfigurationAsync(string[] args, CancellationToken cancellationToken)
{
    string? configPath = null;
    for (var i = 1; i < args.Length; i++)
    {
        if (args[i] != "--config")
            continue;
        if (configPath is not null)
            throw new ArgumentException("Option '--config' can be specified only once.");
        if (++i >= args.Length)
            throw new ArgumentException("Option '--config' requires a value.");
        configPath = args[i];
    }

    return configPath is null
        ? HelixConfiguration.Default
        : await HelixConfiguration.LoadAsync(configPath, cancellationToken);
}

static void Print(Block block, int depth)
{
    var indent = new string(' ', depth * 2);
    Console.WriteLine($"{indent}[{block.Id}] {block.Type} conf={block.Confidence:0.00} {block.Text}");
    foreach (var cell in block.Cells)
    {
        Console.WriteLine($"{indent}  cell({cell.Row},{cell.Column}) {cell.Text}");
        foreach (var child in cell.Content.Where(c => c.Type is ElementType.Table or ElementType.Picture))
            Print(child, depth + 2);
    }
    foreach (var child in block.Children)
        Print(child, depth + 1);
}
