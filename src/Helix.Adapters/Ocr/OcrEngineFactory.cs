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
        if (config.TesseractEnabled)
            engines.Add(new TesseractOcrEngine(config));
        return engines;
    }
}
