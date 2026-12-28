using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Runtime;
using Sdcb.SimdPaddleOCR;
using Sdcb.SimdPaddleOCR.Models.ChineseV6Small;
using Sdcb.SimdPaddleOCR.Models.CyrillicV5;
using Sdcb.SimdPaddleOCR.Models.GreekV5;

namespace Helix.Adapters.Ocr;

internal sealed class PaddleOcrEngine : IOcrEngine
{
    private static readonly (string Engine, string ModelVersion)[] Labels =
    [
        ("paddle-ppocrv6-small", "PP-OCRv6_small"),
        ("paddle-ppocrv5-greek", "el_PP-OCRv5_mobile_rec"),
        ("paddle-ppocrv5-cyrillic", "cyrillic_PP-OCRv5_mobile_rec")
    ];

    private readonly HashSet<OcrScript> _allowedScripts;
    private readonly PaddleOcrOptions _options;
    private readonly Lazy<PaddleOcrAll>[] _models;
    private readonly Func<PaddleOcrAll>[] _loaders;
    private readonly SemaphoreSlim[] _modelGates;
    private readonly object _gate = new();
    private bool _disposed;

    public PaddleOcrEngine(HelixConfiguration config)
    {
        _allowedScripts = OcrLanguageRouting.ScriptsFor(config);
        var threads = Math.Max(1, config.MaxDegreeOfParallelism);
        _options = new PaddleOcrOptions
        {
            UseDirectionClassification = true,
            LineWorkerCount = threads,
            DetIntraOpThreads = threads,
            PreprocessWorkerCount = threads
        };
        _loaders =
        [
            LoadLatin,
            () => LoadSpecialized(GreekV5Model.OpenRead, GreekV5Model.OpenDictionary),
            () => LoadSpecialized(CyrillicV5Model.OpenRead, CyrillicV5Model.OpenDictionary)
        ];
        _models =
        [
            CreateLoader(PaddleModelKind.LatinV6Small),
            CreateLoader(PaddleModelKind.GreekV5),
            CreateLoader(PaddleModelKind.CyrillicV5)
        ];
        _modelGates = [new SemaphoreSlim(1, 1), new SemaphoreSlim(1, 1), new SemaphoreSlim(1, 1)];
    }

    public string Name => "paddle";

    public async Task<OcrHypothesis> Recognize(Raster image, OcrScript script, ImageProfile profile, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        _ = profile;
        if (!_allowedScripts.Contains(script))
            throw new HelixException(HelixErrorKind.InvalidConfiguration, $"OCR script '{script}' is not enabled for this invocation.");

        var kind = OcrLanguageRouting.ModelFor(script);
        var gate = _modelGates[(int)kind];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var engine = _models[(int)kind].Value;
            cancellationToken.ThrowIfCancellationRequested();

            var result = engine.Run(
                image.Pixels,
                image.Width,
                image.Height,
                image.Stride,
                ImagePixelFormat.Bgra32,
                new PaddleOcrRunOptions { ReturnCtcAlignment = true });

            var (engineName, modelVersion) = Labels[(int)kind];
            var tokens = new List<RecognizedToken>();
            foreach (var line in result.Lines)
            {
                cancellationToken.ThrowIfCancellationRequested();
                tokens.AddRange(WordTokenizer.FromLine(line, engineName, modelVersion, image.Width, image.Height));
            }

            return new OcrHypothesis(engineName, "standard", [.. tokens], []);
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var model in _models)
            {
                if (model.IsValueCreated)
                    model.Value.Dispose();
            }
            foreach (var gate in _modelGates)
                gate.Dispose();
        }
    }

    private Lazy<PaddleOcrAll> CreateLoader(PaddleModelKind kind) =>
        new(() => Load(kind), LazyThreadSafetyMode.ExecutionAndPublication);

    private PaddleOcrAll Load(PaddleModelKind kind)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var index = (int)kind;
        if ((uint)index >= (uint)_loaders.Length)
            throw new HelixException(HelixErrorKind.InternalFailure, $"Unknown Paddle model '{kind}'.");
        return _loaders[index]();
    }

    private PaddleOcrAll LoadLatin()
    {
        var bundle = ChineseV6SmallModels.Default;
        using var detection = bundle.Detection.OpenRead();
        using var classification = (bundle.Classification ?? throw new HelixException(HelixErrorKind.InternalFailure, "PP-OCRv6 classification model is missing.")).OpenRead();
        using var recognition = bundle.Recognition.OpenRead();
        using var dictionary = bundle.Dictionary.OpenRead();
        return PaddleOcrAll.Load(detection, classification, recognition, dictionary, _options);
    }

    private PaddleOcrAll LoadSpecialized(Func<Stream> openRecognition, Func<Stream> openDictionary)
    {
        var bundle = ChineseV6SmallModels.Default;
        using var detection = bundle.Detection.OpenRead();
        using var classification = (bundle.Classification ?? throw new HelixException(HelixErrorKind.InternalFailure, "PP-OCRv6 classification model is missing.")).OpenRead();
        using var recognition = openRecognition();
        using var dictionary = openDictionary();
        return PaddleOcrAll.Load(detection, classification, recognition, dictionary, _options);
    }
}
