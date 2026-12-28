using System.Collections.Frozen;
using Helix.Adapters.Contracts;
using Helix.Adapters.Language;

namespace Helix.Adapters.Ocr;

internal static class OcrLanguageRouting
{
    private static readonly FrozenDictionary<OcrScript, PaddleModelKind> Models = new Dictionary<OcrScript, PaddleModelKind>
    {
        [OcrScript.Latin] = PaddleModelKind.LatinV6Small,
        [OcrScript.Greek] = PaddleModelKind.GreekV5,
        [OcrScript.Cyrillic] = PaddleModelKind.CyrillicV5
    }.ToFrozenDictionary();

    public static PaddleModelKind ModelFor(OcrScript script)
    {
        if (!Models.TryGetValue(script, out var model))
            throw new HelixException(HelixErrorKind.InvalidConfiguration, $"No OCR model is registered for script '{script}'.");
        return model;
    }

    public static HashSet<OcrScript> ScriptsFor(HelixConfiguration config)
    {
        var languages = config.Languages;
        if (languages is null || languages.Length == 0)
            return [OcrScript.Latin, OcrScript.Greek, OcrScript.Cyrillic];

        var scripts = new HashSet<OcrScript>();
        foreach (var code in languages)
        {
            if (!LanguageCatalog.TryNormalize(code, out var language))
                throw new HelixException(HelixErrorKind.InvalidConfiguration, $"Unsupported language '{code}'.");
            scripts.Add(LanguageCatalog.ScriptOf(language));
        }
        return scripts;
    }
}

internal enum PaddleModelKind
{
    LatinV6Small,
    GreekV5,
    CyrillicV5
}
