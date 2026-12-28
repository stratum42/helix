using System.Collections.Frozen;
using Helix.Adapters.Contracts;

namespace Helix.Adapters.Language;

internal static class LanguageCatalog
{
    public static readonly string[] OfficialEuLanguages =
    [
        "bg", "hr", "cs", "da", "nl", "en", "et", "fi", "fr", "de", "el", "hu",
        "ga", "it", "lv", "lt", "mt", "pl", "pt", "ro", "sk", "sl", "es", "sv"
    ];

    private static readonly FrozenDictionary<string, OcrScript> Scripts = new Dictionary<string, OcrScript>(StringComparer.Ordinal)
    {
        ["bg"] = OcrScript.Cyrillic,
        ["el"] = OcrScript.Greek,
        ["hr"] = OcrScript.Latin,
        ["cs"] = OcrScript.Latin,
        ["da"] = OcrScript.Latin,
        ["nl"] = OcrScript.Latin,
        ["en"] = OcrScript.Latin,
        ["et"] = OcrScript.Latin,
        ["fi"] = OcrScript.Latin,
        ["fr"] = OcrScript.Latin,
        ["de"] = OcrScript.Latin,
        ["hu"] = OcrScript.Latin,
        ["ga"] = OcrScript.Latin,
        ["it"] = OcrScript.Latin,
        ["lv"] = OcrScript.Latin,
        ["lt"] = OcrScript.Latin,
        ["mt"] = OcrScript.Latin,
        ["pl"] = OcrScript.Latin,
        ["pt"] = OcrScript.Latin,
        ["ro"] = OcrScript.Latin,
        ["sk"] = OcrScript.Latin,
        ["sl"] = OcrScript.Latin,
        ["es"] = OcrScript.Latin,
        ["sv"] = OcrScript.Latin
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["bul"] = "bg",
        ["hrv"] = "hr",
        ["ces"] = "cs",
        ["cze"] = "cs",
        ["dan"] = "da",
        ["nld"] = "nl",
        ["dut"] = "nl",
        ["eng"] = "en",
        ["est"] = "et",
        ["fin"] = "fi",
        ["fra"] = "fr",
        ["fre"] = "fr",
        ["deu"] = "de",
        ["ger"] = "de",
        ["ell"] = "el",
        ["gre"] = "el",
        ["hun"] = "hu",
        ["gle"] = "ga",
        ["ita"] = "it",
        ["lav"] = "lv",
        ["lit"] = "lt",
        ["mlt"] = "mt",
        ["pol"] = "pl",
        ["por"] = "pt",
        ["ron"] = "ro",
        ["rum"] = "ro",
        ["slk"] = "sk",
        ["slo"] = "sk",
        ["slv"] = "sl",
        ["spa"] = "es",
        ["swe"] = "sv"
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static bool TryNormalize(string? code, out string language)
    {
        language = "";
        if (string.IsNullOrWhiteSpace(code))
            return false;

        var trimmed = code.Trim();
        var separator = trimmed.IndexOfAny(['-', '_']);
        var primary = separator < 0 ? trimmed : trimmed[..separator];
        if (Aliases.TryGetValue(primary, out var aliased))
            primary = aliased;
        primary = primary.ToLowerInvariant();
        if (!Scripts.ContainsKey(primary))
            return false;
        language = primary;
        return true;
    }

    public static OcrScript ScriptOf(string language)
    {
        if (!TryNormalize(language, out var normalized) || !Scripts.TryGetValue(normalized, out var script))
            throw new HelixException(HelixErrorKind.InvalidConfiguration, $"Unsupported language '{language}'.");
        return script;
    }
}
