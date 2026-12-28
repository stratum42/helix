using Helix.Adapters.Contracts;

namespace Helix.Adapters.Language;

public interface ILexicon
{
    IReadOnlyList<string> Languages { get; }
    bool Contains(string language, string word);
    IReadOnlyList<string> Suggest(string language, string word, int maxResults);
    string DetectLanguage(IReadOnlyList<string> words);
    OcrScript ScriptOf(string language);
}

public static class LexiconFactory
{
    public static ILexicon Create(HelixConfiguration config) => Lexicon.Load(config);
}
