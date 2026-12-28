using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Imaging;
using Helix.Adapters.Language;
using Helix.Adapters.Runtime;
using Helix.Adapters.Sources;
using Helix.Processing;
using Helix.Tests;

namespace Helix.Fuzz;

internal static class Program
{
    private sealed class Statistics
    {
        public long Cases;
        public long Accepted;
        public long Rejected;
        public long Failures;
        public long Ticks;
    }

    private static readonly string[] TargetNames =
    [
        "stream", "file", "supplied", "resume", "decode", "preprocess",
        "layout", "transforms", "checkpoint", "configuration", "dictionary", "fusion",
        "units", "lexer", "trigrams"
    ];

    public static async Task<int> Main(string[] args)
    {
        var count = 100_000;
        var seed = 3314;
        var output = Path.Combine(Path.GetTempPath(), "helix-fuzz");
        string? replay = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--cases": count = int.Parse(args[++i]); break;
                case "--seed": seed = int.Parse(args[++i]); break;
                case "--output": output = args[++i]; break;
                case "--replay": replay = args[++i]; break;
                default:
                    Console.Error.WriteLine("Usage: Helix.Fuzz [--cases N] [--seed N] [--output DIR] [--replay FILE]");
                    return 1;
            }
        }

        Directory.CreateDirectory(output);
        using var server = new FuzzVisionServer();
        var seeds = CreateSeeds();
        var statistics = TargetNames.ToDictionary(name => name, _ => new Statistics());
        var failures = new ConcurrentQueue<string>();
        var lexicon = LexiconFactory.Create(HelixConfiguration.Default);
        var watch = Stopwatch.StartNew();

        if (replay is not null)
        {
            var data = await File.ReadAllBytesAsync(replay);
            var name = Path.GetFileNameWithoutExtension(replay);
            var target = name.Split('-')[0];
            var caseSeed = seed;
            var dash = name.LastIndexOf('-');
            if (dash >= 0 && int.TryParse(name[(dash + 1)..], out var index))
                caseSeed = unchecked(seed + index * 7919);
            await Execute(target, data, new Random(caseSeed), server, lexicon, output);
            Console.WriteLine("Replay completed.");
            return 0;
        }

        var next = -1;
        var workers = Enumerable.Range(0, Math.Max(1, Environment.ProcessorCount)).Select(worker => Task.Run(async () =>
        {
            while (true)
            {
                var index = Interlocked.Increment(ref next);
                if (index >= count) break;
                var random = new Random(unchecked(seed + index * 7919));
                var target = TargetNames[index % TargetNames.Length];
                var original = seeds[random.Next(seeds.Length)];
                var data = Mutate(original, random);
                var stats = statistics[target];
                var started = Stopwatch.GetTimestamp();
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    var task = Execute(target, data, random, server, lexicon, output, timeout.Token);
                    var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(35)));
                    if (completed != task)
                    {
                        timeout.Cancel();
                        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
                        throw new TimeoutException("Fuzz case exceeded 30 seconds.");
                    }
                    var accepted = await task;
                    if (accepted) Interlocked.Increment(ref stats.Accepted);
                    else Interlocked.Increment(ref stats.Rejected);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref stats.Failures);
                    var minimized = await Minimize(target, data, seed, server, lexicon, output, ex.GetType());
                    var path = Path.Combine(output, $"{target}-{index}.bin");
                    await File.WriteAllBytesAsync(path, minimized);
                    failures.Enqueue($"{target} case {index}: {ex.GetType().Name}: {ex.Message} ({path})");
                }
                finally
                {
                    Interlocked.Increment(ref stats.Cases);
                    Interlocked.Add(ref stats.Ticks, Stopwatch.GetTimestamp() - started);
                }
            }
        })).ToArray();

        await Task.WhenAll(workers);
        watch.Stop();

        var report = new
        {
            seed,
            cases = count,
            durationSeconds = watch.Elapsed.TotalSeconds,
            targets = statistics.Select(pair => new
            {
                target = pair.Key,
                cases = pair.Value.Cases,
                accepted = pair.Value.Accepted,
                rejected = pair.Value.Rejected,
                failures = pair.Value.Failures,
                workerSeconds = pair.Value.Ticks / (double)Stopwatch.Frequency
            }),
            failures = failures.ToArray()
        };
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(output, "report.json"), json);
        Console.WriteLine(json);
        return failures.IsEmpty ? 0 : 2;
    }

    private static byte[][] CreateSeeds() =>
    [
        FixtureFactory.SimpleDocx(),
        FixtureFactory.BornDigitalPdf(),
        ImageFixtures.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 64, 32),
        ImageFixtures.Encode(SkiaSharp.SKEncodedImageFormat.Png, 64, 32),
        ImageFixtures.Tiff(pages: 2),
        ImageFixtures.Svg()
    ];

    private static HelixConfiguration Configuration(FuzzVisionServer server)
    {
        var config = HelixConfiguration.Default;
        config.MaxDegreeOfParallelism = 1;
        config.ProgrammaticOcrEnabled = false;
        config.TesseractEnabled = false;
        config.Languages = ["en"];
        config.DetectHandwriting = false;
        config.MaxPagePixels = 1_000_000;
        config.RasterizationDpi = 72;
        config.PrimaryVision = new VisionEndpoint
        {
            BaseUrl = server.BaseUrl,
            ApiKey = "fuzz",
            Model = "fuzz",
            Image = VisionImageSettings.Default,
            Timeout = TimeSpan.FromSeconds(10),
            RetryLimit = 0
        };
        return config;
    }

    private static async Task<bool> Execute(
        string target, byte[] data, Random random, FuzzVisionServer server, ILexicon lexicon, string output, CancellationToken cancellationToken = default)
    {
        var config = Configuration(server);
        var extractor = new HelixExtractor();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(20));
        if (random.Next(40) == 0)
            cancellation.Cancel();

        try
        {
            switch (target)
            {
                case "stream":
                    return Check(await extractor.ExtractAsync(new MemoryStream(data), config, cancellation.Token));
                case "file":
                {
                    var path = Path.Combine(output, $"input-{Guid.NewGuid():N}.bin");
                    try
                    {
                        await File.WriteAllBytesAsync(path, data);
                        return Check(await extractor.ExtractAsync(path, config, cancellation.Token));
                    }
                    finally
                    {
                        File.Delete(path);
                    }
                }
                case "supplied":
                    return Check(await extractor.ExtractAsync(
                        [new PageImage { PageNumber = 1, Bytes = data, MediaType = "application/octet-stream" }],
                        config, cancellation.Token));
                case "resume":
                {
                    var checkpoint = random.Next(2) == 0 ? data : Encoding.UTF8.GetBytes(
                        """{"Version":2,"Fingerprint":"invalid","Pages":[]}""");
                    return Check(await extractor.ExtractResumableAsync(
                        new MemoryStream(FixtureFactory.SimpleDocx()), config, checkpoint, cancellation.Token));
                }
                case "configuration":
                {
                    var values = new[] { int.MinValue, -1, 0, 1, 2, int.MaxValue };
                    var value = values[random.Next(values.Length)];
                    switch (random.Next(7))
                    {
                        case 0: config.MaxDegreeOfParallelism = value; break;
                        case 1: config.MaxPagePixels = value; break;
                        case 2: config.RasterizationDpi = value; break;
                        case 3: config.MaxMemoryBytes = value; break;
                        case 4: config.PrimaryVision.Image.MaxWidth = value; break;
                        case 5: config.Limits.MaxNestingDepth = value; break;
                        default:
                            config.Embeddings = new EmbeddingEndpoint
                            {
                                BaseUrl = "https://embed.example.internal/v1",
                                Model = "document-embed",
                                Dimensions = 256,
                                MaxContextTokens = value,
                                BatchSize = 16,
                                Timeout = TimeSpan.FromSeconds(5)
                            };
                            break;
                    }
                    return Check(await extractor.ExtractAsync(new MemoryStream(data), config, cancellation.Token));
                }
            }

            using var runtime = new ExecutionRuntime(1 + random.Next(2), config.MaxMemoryBytes, cancellation.Token);
            try
            {
                switch (target)
                {
                    case "decode":
                    {
                        using var source = DocumentSources.Open(data, config, new SecurityBudget(config), runtime, cancellation.Token);
                        for (var i = 0; i < source.Pages.Count; i++)
                        {
                            _ = source.LoadPage(i, cancellation.Token);
                            if (source.Kind != DocumentKind.Docx && source.Kind != DocumentKind.Email)
                            {
                                using var rendered = source.RenderPage(i, cancellation.Token);
                            }
                        }
                        break;
                    }
                    case "preprocess":
                    {
                        using var image = RasterCodec.Decode(data, new SecurityBudget(config), runtime);
                        using var prepared = await runtime.CpuAsync("fuzz-preprocess", 1, ct =>
                            new ImagePreprocessor(config, runtime).Prepare(
                                new RenderedPage(image, Transform.Identity), DocumentKind.Png, ct));
                        var mapped = prepared.ToPage.Map(new BoundingBox(0, 0, prepared.Color.Width, prepared.Color.Height));
                        Require(Finite(mapped), "Preprocessing produced non-finite coordinates.");
                        break;
                    }
                    case "layout":
                    {
                        var tokens = Enumerable.Range(0, random.Next(0, 40)).Select(i =>
                            new RecognizedToken(
                                data.Length == 0 ? "x" : Convert.ToHexString(data.AsSpan(i % data.Length, 1)),
                                new BoundingBox(random.Next(0, 500), random.Next(0, 500), random.Next(1, 80), random.Next(1, 30)),
                                random.NextDouble(), "fuzz", "")).ToArray();
                        var blocks = Layout.fromTokens(tokens, [], [], []);
                        foreach (var block in blocks)
                            Require(Finite(block.Bounds), "Layout produced non-finite coordinates.");
                        break;
                    }
                    case "transforms":
                    {
                        double Value() => (random.NextDouble() - 0.5) * 1000;
                        var transform = Transform.Translation(Value(), Value())
                            .Then(Transform.Scale(1 + random.NextDouble(), 1 + random.NextDouble()));
                        var roundTrip = transform.Then(transform.Inverse());
                        var point = roundTrip.Map(Value(), Value());
                        Require(double.IsFinite(point.X) && double.IsFinite(point.Y), "Transform round trip is not finite.");
                        break;
                    }
                    case "checkpoint":
                        _ = Checkpoint.restore(data, "fingerprint", Microsoft.FSharp.Collections.SetModule.OfSeq(new[] { 1 }));
                        break;
                    case "dictionary":
                    {
                        var text = Encoding.UTF8.GetString(data.AsSpan(0, Math.Min(data.Length, 200)));
                        var token = new RecognizedToken(text, new BoundingBox(0, 0, 100, 20), random.NextDouble(), "fuzz", "");
                        var hypothesis = new OcrHypothesis("fuzz", "red", [token], []);
                        var result = Recognition.disambiguate(lexicon, config, [hypothesis]);
                        Require(result.Item1.All(t => t.Text is not null), "Dictionary returned null text.");
                        break;
                    }
                    case "units":
                    {
                        var text = Encoding.UTF8.GetString(data.AsSpan(0, Math.Min(data.Length, 400)));
                        if (random.Next(8) == 0) text += "\uD800";
                        var heading = Elements.create(ElementType.Heading, "Article 12. Liability", new BoundingBox(0, 0, 200, 20), 1, Elements.source("fuzz"));
                        heading.Id = "h1";
                        var body = Elements.create(ElementType.Paragraph, text, new BoundingBox(0, 24, 200, 40), 1, Elements.source("fuzz"));
                        body.Id = "p1";
                        var page = new Page { Number = 1, Width = 600, Height = 800, Blocks = [heading, body] };
                        var units = StructuralUnits.buildDocument(128000, [page]);
                        Require(units.All(unit => unit.Text is not null && unit.PartCount >= 1), "Structural units returned invalid parts.");
                        Require(units.Where(unit => unit.ElementId == "p1").All(unit => unit.PartCount == 1), "A paragraph within the context limit was split.");
                        var section = units.FirstOrDefault(unit => unit.Id == "h1:section");
                        Require(section is null || section.Text.Contains("Article 12. Liability", StringComparison.Ordinal), "Subsection unit dropped its heading.");
                        break;
                    }
                    case "lexer":
                    {
                        var text = Encoding.UTF8.GetString(data.AsSpan(0, Math.Min(data.Length, 400)));
                        if (random.Next(8) == 0) text += "\uD800";
                        var block = Elements.create(ElementType.Paragraph, text, new BoundingBox(0, 0, 200, 20), 1, Elements.source("fuzz"));
                        block.Id = "p1";
                        var page = new Page { Number = 1, Width = 600, Height = 800, Blocks = [block] };
                        var lexemes = Lexer.analyze(lexicon, config, page);
                        Require(lexemes.All(lexeme => lexeme.Surface is not null && lexeme.Length >= 0), "Lexer returned an invalid lexeme.");
                        break;
                    }
                    case "trigrams":
                    {
                        var text = Encoding.UTF8.GetString(data.AsSpan(0, Math.Min(data.Length, 400)));
                        if (random.Next(8) == 0) text += "\uD800";
                        var block = Elements.create(ElementType.Paragraph, text, new BoundingBox(0, 0, 200, 20), 1, Elements.source("fuzz"));
                        block.Id = "p1";
                        var page = new Page { Number = 1, Width = 600, Height = 800, Blocks = [block] };
                        var trigrams = Trigrams.generate(page);
                        Require(trigrams.All(trigram => trigram.Value is not null && trigram.ElementId == "p1"), "Trigrams crossed an element boundary.");
                        break;
                    }
                    case "fusion":
                    {
                        var text = Encoding.UTF8.GetString(data.AsSpan(0, Math.Min(data.Length, 300)));
                        var a = Elements.create(ElementType.Paragraph, text, new BoundingBox(0, 0, 100, 20), 0.8, Elements.source("native"));
                        var b = Elements.create(ElementType.Paragraph, new string(text.Reverse().ToArray()), new BoundingBox(1, 0, 100, 20), 0.7, Elements.source("ocr"));
                        var fused = Fusion.fuse(new Fusion.Context(true, false, true),
                            [new Fusion.Candidate(a, Fusion.Origin.Native), new Fusion.Candidate(b, Fusion.Origin.Ocr)]);
                        var identified = Fusion.identify(1, fused);
                        Require(identified.Select(x => x.Id).Distinct().Count() == identified.Length, "Fusion produced duplicate identifiers.");
                        break;
                    }
                    default:
                        throw new InvalidOperationException($"Unknown fuzz target '{target}'.");
                }
                return true;
            }
            finally
            {
                Require(runtime.Buffers.Outstanding == 0, $"Target '{target}' leaked {runtime.Buffers.Outstanding} buffers.");
            }
        }
        catch (HelixException)
        {
            return false;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return false;
        }
    }

    private static bool Check(HelixResult result)
    {
        Require(result is not null, "Public API returned null.");
        if (!result!.Succeeded)
        {
            Require(result.Error is not null, "Failed result has no error.");
            Require(result.Error!.Kind != HelixErrorKind.InternalFailure,
                $"Public API returned an internal failure: {result.Error.Message}");
            return false;
        }

        var ids = new HashSet<string>();
        foreach (var page in result.Document.Pages)
            foreach (var block in page.Blocks)
                CheckBlock(block, "", page, ids);
        foreach (var relationship in result.Document.Relationships)
            Require(ids.Contains(relationship.From) && ids.Contains(relationship.To), "Relationship refers to a missing element.");
        return true;
    }

    private static void CheckBlock(Block block, string parent, Page page, HashSet<string> ids)
    {
        Require(!string.IsNullOrEmpty(block.Id) && ids.Add(block.Id), "Element identifier is missing or duplicated.");
        Require(block.ParentId == parent, "Element parent identifier is inconsistent.");
        Require(Finite(block.Bounds), "Element bounds are not finite.");
        Require(block.Bounds.X >= -0.001 && block.Bounds.Y >= -0.001
            && block.Bounds.Right <= page.Width + 0.001 && block.Bounds.Bottom <= page.Height + 0.001,
            "Element bounds are outside the page.");
        foreach (var cell in block.Cells)
        {
            Require(cell.Row >= 0 && cell.Column >= 0 && cell.RowSpan >= 1 && cell.ColumnSpan >= 1, "Table cell span is invalid.");
            foreach (var child in cell.Content)
                CheckBlock(child, block.Id, page, ids);
        }
        foreach (var child in block.Children)
            CheckBlock(child, block.Id, page, ids);
    }

    private static bool Finite(BoundingBox box) =>
        double.IsFinite(box.X) && double.IsFinite(box.Y) && double.IsFinite(box.Width) && double.IsFinite(box.Height)
        && box.Width >= 0 && box.Height >= 0;

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvariantException(message);
    }

    private sealed class InvariantException(string message) : Exception(message);

    private static byte[] Mutate(byte[] input, Random random)
    {
        var data = input.ToList();
        switch (random.Next(10))
        {
            case 0:
                return input.ToArray();
            case 1:
                for (var i = 0; i < 1 + random.Next(8) && data.Count > 0; i++)
                    data[random.Next(data.Count)] ^= (byte)(1 << random.Next(8));
                break;
            case 2:
                return input[..random.Next(input.Length + 1)];
            case 3:
                data.InsertRange(random.Next(data.Count + 1), Enumerable.Range(0, random.Next(1, 16)).Select(_ => (byte)random.Next(256)));
                break;
            case 4:
                if (data.Count > 0)
                {
                    var start = random.Next(data.Count);
                    data.RemoveRange(start, Math.Min(data.Count - start, random.Next(1, 32)));
                }
                break;
            case 5:
                if (data.Count > 0)
                {
                    var start = random.Next(data.Count);
                    var length = Math.Min(data.Count - start, random.Next(1, 128));
                    data.InsertRange(random.Next(data.Count + 1), data.GetRange(start, length));
                }
                break;
            case 6:
                if (data.Count >= 4)
                {
                    var offset = random.Next(Math.Min(data.Count - 3, 64));
                    var value = random.Next(2) == 0 ? uint.MaxValue : 0x7fffffffu;
                    var bytes = BitConverter.GetBytes(value);
                    for (var i = 0; i < 4; i++) data[offset + i] = bytes[i];
                }
                break;
            case 7:
                return MutateStructured(input, random);
            case 8:
                return MutateStructured(input, random);
            default:
                if (data.Count > 0)
                {
                    var offset = random.Next(data.Count);
                    data[offset] = (byte)random.Next(256);
                }
                break;
        }
        return data.ToArray();
    }

    private static byte[] MutateStructured(byte[] input, Random random)
    {
        if (input.Length >= 4 && input[0] == 'P' && input[1] == 'K')
        {
            try
            {
                using var source = new ZipArchive(new MemoryStream(input), ZipArchiveMode.Read);
                using var output = new MemoryStream();
                using (var target = new ZipArchive(output, ZipArchiveMode.Create, true))
                {
                    var selected = random.Next(Math.Max(1, source.Entries.Count));
                    for (var i = 0; i < source.Entries.Count; i++)
                    {
                        var entry = source.Entries[i];
                        using var reader = entry.Open();
                        using var content = new MemoryStream();
                        reader.CopyTo(content);
                        var bytes = content.ToArray();
                        if (i == selected && bytes.Length > 0)
                            bytes[random.Next(bytes.Length)] = (byte)'<';
                        using var writer = target.CreateEntry(entry.FullName).Open();
                        writer.Write(bytes);
                    }
                }
                return output.ToArray();
            }
            catch (InvalidDataException)
            {
                return input;
            }
        }

        var text = Encoding.UTF8.GetString(input);
        if (text.Contains("<svg", StringComparison.Ordinal))
        {
            var insertions = new[]
            {
                "<script>alert(1)</script>",
                "<g transform=\"matrix(1e309 0 0 1 0 0)\"><text>x</text></g>",
                "<image href=\"https://example.invalid/a.png\"/>",
                string.Concat(Enumerable.Repeat("<g>", 40)) + string.Concat(Enumerable.Repeat("</g>", 40)),
                "<foreignObject><div>x</div></foreignObject>"
            };
            return Encoding.UTF8.GetBytes(text.Replace("</svg>", insertions[random.Next(insertions.Length)] + "</svg>", StringComparison.Ordinal));
        }

        var copy = input.ToArray();
        if (text.StartsWith("%PDF-", StringComparison.Ordinal))
        {
            var index = text.LastIndexOf("startxref", StringComparison.Ordinal);
            if (index >= 0)
                return Encoding.Latin1.GetBytes(text[..index] + "startxref\n999999999\n%%EOF");
        }
        if (copy.Length > 24 && copy[0] == 0x89)
        {
            copy[16] = 0x7f;
            return copy;
        }
        if (copy.Length > 8 && copy[0] is (byte)'I' or (byte)'M')
        {
            copy[4] = 0xff;
            copy[5] = 0xff;
        }
        return copy;
    }

    private static async Task<byte[]> Minimize(
        string target, byte[] data, int seed, FuzzVisionServer server, ILexicon lexicon, string output, Type failureType)
    {
        var current = data;
        for (var attempt = 0; attempt < 8 && current.Length > 1; attempt++)
        {
            var candidate = attempt % 2 == 0
                ? current[..(current.Length / 2)]
                : current[(current.Length / 2)..];
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var task = Execute(target, candidate, new Random(seed), server, lexicon, output, timeout.Token);
                if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5))) != task)
                    break;
                await task;
            }
            catch (Exception ex) when (ex.GetType() == failureType)
            {
                current = candidate;
            }
            catch (Exception)
            {
                // A different failure does not preserve the original case.
            }
        }
        return current;
    }
}
