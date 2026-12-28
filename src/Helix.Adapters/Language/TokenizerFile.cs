using System.Text.Json;
using Helix;
using Microsoft.ML.Tokenizers;

namespace Helix.Adapters.Language;

/// <summary>Loads a tokenizer file and counts tokens for one extraction.</summary>
public static class TokenizerFile
{
    public const int MaxBytes = 32 * 1024 * 1024;

    /// <summary>Returns a token counter for a Hugging Face tokenizer.json or a tiktoken encoding file.</summary>
    public static Func<string, int> Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new HelixException(HelixErrorKind.InvalidConfiguration, "Tokenizer path is required.");
        if (!File.Exists(path))
            throw new HelixException(HelixErrorKind.InvalidConfiguration, "Tokenizer file was not found.");

        var info = new FileInfo(path);
        if (info.Length <= 0 || info.Length > MaxBytes)
            throw new HelixException(HelixErrorKind.InvalidConfiguration, "Tokenizer file must be between 1 byte and 32 MiB.");

        try
        {
            var tokenizer = LooksLikeJson(path) ? LoadJson(path) : LoadTiktoken(path);
            return text =>
            {
                if (string.IsNullOrEmpty(text))
                    return 0;
                var count = tokenizer.CountTokens(text);
                return count < 0 ? 0 : count;
            };
        }
        catch (HelixException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            throw new HelixException(HelixErrorKind.InvalidConfiguration, "Tokenizer file could not be read.", ex);
        }
    }

    private static bool LooksLikeJson(string path)
    {
        using var stream = File.OpenRead(path);
        int value;
        do
        {
            value = stream.ReadByte();
        }
        while (value is ' ' or '\t' or '\r' or '\n');
        return value == '{';
    }

    private static Tokenizer LoadTiktoken(string path) =>
        TiktokenTokenizer.Create(path, preTokenizer: null, normalizer: null, specialTokens: null, cacheSize: 0);

    private static Tokenizer LoadJson(string path)
    {
        using var stream = File.OpenRead(path);
        using var document = JsonDocument.Parse(stream);
        if (!document.RootElement.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.Object)
            throw new HelixException(HelixErrorKind.InvalidConfiguration, "Tokenizer JSON does not contain a model object.");

        var type = model.TryGetProperty("type", out var typeElement) ? typeElement.GetString() ?? "" : "";
        return type.ToUpperInvariant() switch
        {
            "BPE" => LoadBpe(model),
            "WORDPIECE" => LoadWordPiece(path, model),
            "UNIGRAM" => LoadUnigram(path),
            _ => throw new HelixException(HelixErrorKind.InvalidConfiguration, "Tokenizer JSON model type must be BPE, WordPiece, or Unigram.")
        };
    }

    private static Tokenizer LoadUnigram(string path)
    {
        using var stream = File.OpenRead(path);
        return SentencePieceTokenizer.CreateFromTokenizerJson(stream, addBeginningOfSentence: false, addEndOfSentence: false);
    }

    private static Tokenizer LoadWordPiece(string path, JsonElement model)
    {
        if (!model.TryGetProperty("vocab", out var vocab) || vocab.ValueKind != JsonValueKind.Object)
            throw new HelixException(HelixErrorKind.InvalidConfiguration, "WordPiece tokenizer JSON does not contain a vocabulary.");

        var words = vocab.EnumerateObject()
            .OrderBy(item => item.Value.GetInt32())
            .Select(item => item.Name)
            .ToArray();
        var options = new WordPieceOptions
        {
            UnknownToken = model.TryGetProperty("unk_token", out var unk) ? unk.GetString() ?? "[UNK]" : "[UNK]",
            ContinuingSubwordPrefix = model.TryGetProperty("continuing_subword_prefix", out var prefix) ? prefix.GetString() ?? "##" : "##"
        };
        var vocabPath = Path.Combine(Path.GetTempPath(), "helix-vocab-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            File.WriteAllLines(vocabPath, words);
            return WordPieceTokenizer.Create(vocabPath, options);
        }
        finally
        {
            if (File.Exists(vocabPath))
                File.Delete(vocabPath);
        }
    }

    private static Tokenizer LoadBpe(JsonElement model)
    {
        if (!model.TryGetProperty("vocab", out var vocab) || vocab.ValueKind != JsonValueKind.Object)
            throw new HelixException(HelixErrorKind.InvalidConfiguration, "BPE tokenizer JSON does not contain a vocabulary.");
        if (!model.TryGetProperty("merges", out var merges) || merges.ValueKind != JsonValueKind.Array)
            throw new HelixException(HelixErrorKind.InvalidConfiguration, "BPE tokenizer JSON does not contain merges.");

        var vocabulary = vocab.EnumerateObject().ToDictionary(item => item.Name, item => item.Value.GetInt32(), StringComparer.Ordinal);
        var pairs = new List<string>();
        foreach (var merge in merges.EnumerateArray())
        {
            if (merge.ValueKind == JsonValueKind.String)
                pairs.Add(merge.GetString() ?? "");
            else if (merge.ValueKind == JsonValueKind.Array && merge.GetArrayLength() == 2)
                pairs.Add(merge[0].GetString() + " " + merge[1].GetString());
            else
                throw new HelixException(HelixErrorKind.InvalidConfiguration, "BPE tokenizer JSON contains an invalid merge.");
        }

        var options = new BpeOptions(vocabulary)
        {
            Merges = pairs,
            UnknownToken = model.TryGetProperty("unk_token", out var unk) ? unk.GetString() : null,
            ContinuingSubwordPrefix = model.TryGetProperty("continuing_subword_prefix", out var prefix) ? prefix.GetString() : null,
            EndOfWordSuffix = model.TryGetProperty("end_of_word_suffix", out var suffix) ? suffix.GetString() : null
        };
        return BpeTokenizer.Create(options);
    }
}
