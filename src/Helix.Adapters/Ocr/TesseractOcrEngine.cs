using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Runtime;
using SkiaSharp;
using Tesseract;

namespace Helix.Adapters.Ocr;

internal sealed class TesseractOcrEngine : IOcrEngine
{
    private readonly string _tessDataPath;
    private readonly string _language;
    private readonly ConcurrentBag<TesseractEngine> _idle = [];
    private readonly SemaphoreSlim _slots;
    private readonly object _gate = new();
    private readonly List<TesseractEngine> _created = [];
    private bool _disposed;

    public TesseractOcrEngine(HelixConfiguration config, string tessDataPath, string language)
    {
        _tessDataPath = tessDataPath;
        _language = language;
        _slots = new SemaphoreSlim(Math.Max(1, config.MaxDegreeOfParallelism));
        if (!TesseractNative.Ensure())
            throw new HelixException(HelixErrorKind.InvalidConfiguration, "Tesseract native library could not be loaded.");
    }

    public string Name => "tesseract";

    public async Task<OcrHypothesis> Recognize(Raster image, OcrScript script, ImageProfile profile, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        _ = script;

        var png = EncodePng(image);
        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        TesseractEngine? engine = null;
        try
        {
            engine = Rent();
            engine.DefaultPageSegMode = profile == ImageProfile.Screenshot ? PageSegMode.SparseText : PageSegMode.Auto;
            using var pix = Pix.LoadFromMemory(png);
            using var page = engine.Process(pix);
            using var iterator = page.GetIterator();
            var tokens = new List<RecognizedToken>();
            iterator.Begin();
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!iterator.TryGetBoundingBox(PageIteratorLevel.Word, out var rect))
                    continue;
                var text = iterator.GetText(PageIteratorLevel.Word);
                if (string.IsNullOrWhiteSpace(text))
                    continue;
                tokens.Add(new RecognizedToken(
                    text.Trim(),
                    BoundingBox.FromEdges(rect.X1, rect.Y1, rect.X2, rect.Y2),
                    iterator.GetConfidence(PageIteratorLevel.Word) / 100.0,
                    "tesseract",
                    _language));
            } while (iterator.Next(PageIteratorLevel.Word));

            return new OcrHypothesis("tesseract", "standard", [.. tokens], []);
        }
        finally
        {
            if (engine is not null)
                _idle.Add(engine);
            _slots.Release();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var engine in _created)
                engine.Dispose();
            _created.Clear();
            _slots.Dispose();
        }
    }

    private TesseractEngine Rent()
    {
        if (_idle.TryTake(out var engine))
            return engine;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            engine = new TesseractEngine(_tessDataPath, _language, EngineMode.Default);
            _created.Add(engine);
            return engine;
        }
    }

    private static byte[] EncodePng(Raster image)
    {
        var handle = GCHandle.Alloc(image.Data, GCHandleType.Pinned);
        try
        {
            var info = new SKImageInfo(image.Width, image.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var bitmap = new SKBitmap();
            if (!bitmap.InstallPixels(info, handle.AddrOfPinnedObject(), image.Stride))
                throw new HelixException(HelixErrorKind.InternalFailure, "OCR raster could not be wrapped for Tesseract.");
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100)
                ?? throw new HelixException(HelixErrorKind.InternalFailure, "OCR raster could not be encoded for Tesseract.");
            return encoded.ToArray();
        }
        finally
        {
            handle.Free();
        }
    }
}
