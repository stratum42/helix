using System.Collections.Frozen;
using Helix.Adapters.Language;

namespace Helix.Adapters.Ocr;

/// <summary>Resolves Tesseract language data and maps Helix language codes to traineddata names.</summary>
public static class TessDataCatalog
{
    private static readonly FrozenDictionary<string, string> TrainedData = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["bg"] = "bul",
        ["hr"] = "hrv",
        ["cs"] = "ces",
        ["da"] = "dan",
        ["nl"] = "nld",
        ["en"] = "eng",
        ["et"] = "est",
        ["fi"] = "fin",
        ["fr"] = "fra",
        ["de"] = "deu",
        ["el"] = "ell",
        ["hu"] = "hun",
        ["ga"] = "gle",
        ["it"] = "ita",
        ["lv"] = "lav",
        ["lt"] = "lit",
        ["mt"] = "mlt",
        ["pl"] = "pol",
        ["pt"] = "por",
        ["ro"] = "ron",
        ["sk"] = "slk",
        ["sl"] = "slv",
        ["es"] = "spa",
        ["sv"] = "swe"
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static string TrainedDataName(string language)
    {
        if (!LanguageCatalog.TryNormalize(language, out var normalized) || !TrainedData.TryGetValue(normalized, out var name))
            throw new HelixException(HelixErrorKind.InvalidConfiguration, $"Unsupported language '{language}'.");
        return name;
    }

    public static string LanguageString(HelixConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.Languages is { Length: > 0 })
        {
            var names = config.Languages
                .Select(TrainedDataName)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            return string.Join("+", names);
        }

        return string.IsNullOrWhiteSpace(config.TesseractLanguage) ? "eng" : config.TesseractLanguage.Trim();
    }

    public static bool TryResolve(HelixConfiguration config, out string path, out string languages)
    {
        ArgumentNullException.ThrowIfNull(config);
        path = "";
        languages = LanguageString(config);
        if (!string.IsNullOrWhiteSpace(config.TessDataPath))
        {
            if (!Directory.Exists(config.TessDataPath))
                return false;
            path = config.TessDataPath;
            return HasAnyLanguage(path, languages);
        }

        foreach (var candidate in Candidates())
        {
            if (Directory.Exists(candidate) && HasAnyLanguage(candidate, languages))
            {
                path = candidate;
                return true;
            }
        }

        return false;
    }

    public static IEnumerable<string> Candidates()
    {
        var prefix = Environment.GetEnvironmentVariable("TESSDATA_PREFIX");
        if (!string.IsNullOrWhiteSpace(prefix))
        {
            yield return prefix;
            yield return Path.Combine(prefix, "tessdata");
        }

        yield return "/usr/share/tessdata";
        const string root = "/usr/share/tesseract-ocr";
        if (!Directory.Exists(root))
            yield break;
        foreach (var directory in Directory.EnumerateDirectories(root).OrderByDescending(item => item, StringComparer.Ordinal))
            yield return Path.Combine(directory, "tessdata");
    }

    private static bool HasAnyLanguage(string path, string languages)
    {
        foreach (var name in languages.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (File.Exists(Path.Combine(path, name + ".traineddata")))
                return true;
        }
        return false;
    }

    public static string AvailableLanguages(string path, string languages)
    {
        var available = languages
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(name => File.Exists(Path.Combine(path, name + ".traineddata")))
            .ToArray();
        return available.Length == 0 ? languages : string.Join("+", available);
    }
}
