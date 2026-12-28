using Helix.Adapters.Contracts;

namespace Helix.Adapters.Ocr;

public static class OcrEngineFactory
{
    public static IReadOnlyList<IOcrEngine> Create(HelixConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var engines = new List<IOcrEngine>(2);
        if (config.ProgrammaticOcrEnabled)
            engines.Add(new PaddleOcrEngine(config));
        if (config.TesseractEnabled
            && TesseractNative.Ensure()
            && TessDataCatalog.TryResolve(config, out var path, out var languages))
            engines.Add(new TesseractOcrEngine(config, path, TessDataCatalog.AvailableLanguages(path, languages)));
        return engines;
    }

    public static bool TesseractAvailable(HelixConfiguration config) =>
        config.TesseractEnabled && TesseractNative.Ensure() && TessDataCatalog.TryResolve(config, out _, out _);
}
