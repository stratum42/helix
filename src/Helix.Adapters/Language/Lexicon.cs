using System.Collections.Frozen;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using Helix.Adapters.Contracts;

namespace Helix.Adapters.Language;

internal sealed class Lexicon : ILexicon
{
    private readonly FrozenDictionary<string, LanguageIndex> _indexes;
    private readonly FrozenSet<string> _additional;
    private readonly string[] _languages;

    private Lexicon(FrozenDictionary<string, LanguageIndex> indexes, FrozenSet<string> additional)
    {
        _indexes = indexes;
        _additional = additional;
        _languages = [.. indexes.Keys.OrderBy(static language => language, StringComparer.Ordinal)];
    }

    public IReadOnlyList<string> Languages => _languages;

    public static Lexicon Load(HelixConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var requested = ResolveLanguages(config.Languages);
        var indexes = new Dictionary<string, LanguageIndex>(requested.Count, StringComparer.Ordinal);
        foreach (var language in requested)
            indexes.Add(language, LanguageIndex.Load(language));

        var additional = new HashSet<string>(StringComparer.Ordinal);
        if (config.AdditionalVocabulary is not null)
        {
            foreach (var word in config.AdditionalVocabulary)
            {
                var normalized = Normalize(word);
                if (normalized.Length > 0)
                    additional.Add(normalized);
            }
        }

        return new Lexicon(indexes.ToFrozenDictionary(StringComparer.Ordinal), additional.ToFrozenSet(StringComparer.Ordinal));
    }

    public bool Contains(string language, string word)
    {
        var normalized = Normalize(word);
        if (normalized.Length == 0)
            return false;
        if (_additional.Contains(normalized))
            return true;
        return TryIndex(language, out var index) && index.Words.Contains(normalized);
    }

    public IReadOnlyList<string> Suggest(string language, string word, int maxResults)
    {
        if (maxResults <= 0)
            return [];
        var normalized = Normalize(word);
        if (normalized.Length == 0 || !TryIndex(language, out var index))
            return [];
        if (index.Words.Contains(normalized) || _additional.Contains(normalized))
            return [];
        return index.Suggest(normalized, maxResults);
    }

    public string DetectLanguage(IReadOnlyList<string> words)
    {
        if (words is null || words.Count == 0 || _indexes.Count == 0)
            return "";

        var bestLanguage = "";
        var bestHits = 0;
        var considered = 0;
        foreach (var word in words)
        {
            var normalized = Normalize(word);
            if (normalized.Length < 2 || IsNumeric(normalized))
                continue;
            considered++;
        }
        if (considered == 0)
            return "";

        foreach (var language in _languages)
        {
            var hits = 0;
            foreach (var word in words)
            {
                var normalized = Normalize(word);
                if (normalized.Length < 2 || IsNumeric(normalized))
                    continue;
                if (_indexes[language].Words.Contains(normalized) || _additional.Contains(normalized))
                    hits++;
            }
            if (hits > bestHits)
            {
                bestHits = hits;
                bestLanguage = language;
            }
        }

        return bestHits * 2 >= considered ? bestLanguage : "";
    }

    public OcrScript ScriptOf(string language) => LanguageCatalog.ScriptOf(language);

    private bool TryIndex(string language, out LanguageIndex index)
    {
        index = null!;
        return LanguageCatalog.TryNormalize(language, out var normalized) && _indexes.TryGetValue(normalized, out index!);
    }

    private static List<string> ResolveLanguages(string[]? configured)
    {
        if (configured is null || configured.Length == 0)
            return [.. LanguageCatalog.OfficialEuLanguages];

        var languages = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var code in configured)
        {
            if (!LanguageCatalog.TryNormalize(code, out var language))
                throw new HelixException(HelixErrorKind.InvalidConfiguration, $"Unsupported language '{code}'.");
            if (seen.Add(language))
                languages.Add(language);
        }
        return languages;
    }

    internal static string Normalize(string? word)
    {
        if (string.IsNullOrWhiteSpace(word))
            return "";
        var trimmed = word.Trim();
        var start = 0;
        var end = trimmed.Length - 1;
        while (start <= end && IsPunctuation(trimmed[start]))
            start++;
        while (end >= start && IsPunctuation(trimmed[end]))
            end--;
        if (start > end)
            return "";
        return trimmed[start..(end + 1)].Normalize(NormalizationForm.FormC).ToLowerInvariant();
    }

    private static bool IsPunctuation(char value) =>
        char.IsPunctuation(value) && value is not '\'' and not '’' and not '-';

    private static bool IsNumeric(string value)
    {
        foreach (var ch in value)
        {
            if (!char.IsDigit(ch) && ch is not '.' and not ',' and not '/' and not '-')
                return false;
        }
        return true;
    }

    private sealed class LanguageIndex
    {
        private readonly Dictionary<int, string[]> _byLength;

        private LanguageIndex(FrozenSet<string> words, Dictionary<int, string[]> byLength)
        {
            Words = words;
            _byLength = byLength;
        }

        public FrozenSet<string> Words { get; }

        public static LanguageIndex Load(string language)
        {
            var assembly = typeof(Lexicon).Assembly;
            var resource = $"Helix.Adapters.Dictionaries.{language}.txt.gz";
            using var stream = assembly.GetManifestResourceStream(resource)
                ?? throw new HelixException(HelixErrorKind.InternalFailure, $"Dictionary resource '{resource}' is missing.");
            using var gzip = new GZipStream(stream, CompressionMode.Decompress);
            using var reader = new StreamReader(gzip, Encoding.UTF8);
            var words = new HashSet<string>(StringComparer.Ordinal);
            while (reader.ReadLine() is { } line)
            {
                var normalized = Normalize(line);
                if (normalized.Length > 0)
                    words.Add(normalized);
            }

            var grouped = new Dictionary<int, List<string>>();
            foreach (var word in words)
            {
                if (!grouped.TryGetValue(word.Length, out var list))
                {
                    list = [];
                    grouped.Add(word.Length, list);
                }
                list.Add(word);
            }

            var byLength = new Dictionary<int, string[]>(grouped.Count);
            foreach (var (length, list) in grouped)
                byLength[length] = [.. list];
            return new LanguageIndex(words.ToFrozenSet(StringComparer.Ordinal), byLength);
        }

        public IReadOnlyList<string> Suggest(string word, int maxResults)
        {
            var maxDistance = word.Length <= 4 ? 1 : 2;
            var candidates = new List<(int Distance, string Word)>(maxResults * 4);
            for (var length = Math.Max(1, word.Length - maxDistance); length <= word.Length + maxDistance; length++)
            {
                if (!_byLength.TryGetValue(length, out var bucket))
                    continue;
                foreach (var candidate in bucket)
                {
                    var distance = Distance(word, candidate, maxDistance);
                    if (distance <= maxDistance)
                        candidates.Add((distance, candidate));
                }
            }

            candidates.Sort(static (left, right) =>
            {
                var distance = left.Distance.CompareTo(right.Distance);
                return distance != 0 ? distance : string.CompareOrdinal(left.Word, right.Word);
            });

            var results = new List<string>(Math.Min(maxResults, candidates.Count));
            foreach (var candidate in candidates)
            {
                results.Add(candidate.Word);
                if (results.Count == maxResults)
                    break;
            }
            return results;
        }

        private static int Distance(string left, string right, int maxDistance)
        {
            var n = left.Length;
            var m = right.Length;
            if (Math.Abs(n - m) > maxDistance)
                return maxDistance + 1;

            Span<int> previous = stackalloc int[m + 1];
            Span<int> current = stackalloc int[m + 1];
            for (var j = 0; j <= m; j++)
                previous[j] = j;

            for (var i = 1; i <= n; i++)
            {
                current[0] = i;
                var rowMin = current[0];
                var lc = left[i - 1];
                for (var j = 1; j <= m; j++)
                {
                    var cost = lc == right[j - 1] ? 0 : 1;
                    var value = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
                    current[j] = value;
                    if (value < rowMin)
                        rowMin = value;
                }
                if (rowMin > maxDistance)
                    return maxDistance + 1;
                var swap = previous;
                previous = current;
                current = swap;
            }
            return previous[m];
        }
    }
}
