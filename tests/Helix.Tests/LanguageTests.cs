using Helix.Adapters.Language;

namespace Helix.Tests;

public class LanguageTests
{
    private static readonly string[] Languages =
    [
        "bg", "hr", "cs", "da", "nl", "en", "et", "fi", "fr", "de", "el", "hu",
        "ga", "it", "lv", "lt", "mt", "pl", "pt", "ro", "sk", "sl", "es", "sv"
    ];

    [Fact]
    public void All_supported_languages_load_and_recognize_a_common_word()
    {
        var lexicon = LexiconFactory.Create(HelixConfiguration.Default);
        Assert.Equal(Languages.OrderBy(x => x), lexicon.Languages.OrderBy(x => x));
        foreach (var language in Languages)
        {
            Assert.True(lexicon.Contains(language, Sample(language)), $"Dictionary lookup failed for {language}.");
            Assert.Equal(
                language is "el" ? Helix.Adapters.Contracts.OcrScript.Greek
                : language is "bg" ? Helix.Adapters.Contracts.OcrScript.Cyrillic
                : Helix.Adapters.Contracts.OcrScript.Latin,
                lexicon.ScriptOf(language));
        }
    }

    [Fact]
    public void Requested_languages_limit_loaded_dictionaries()
    {
        var config = HelixConfiguration.Default;
        config.Languages = ["fr", "de"];
        var lexicon = LexiconFactory.Create(config);
        Assert.Equal(["de", "fr"], lexicon.Languages.OrderBy(x => x));
        Assert.True(lexicon.Contains("fr", "bonjour"));
        Assert.False(lexicon.Contains("en", "hello"));
    }

    private static string Sample(string language) => language switch
    {
        "bg" => "документ",
        "hr" => "dokument",
        "cs" => "dokument",
        "da" => "dokument",
        "nl" => "document",
        "en" => "document",
        "et" => "dokument",
        "fi" => "asiakirja",
        "fr" => "document",
        "de" => "dokument",
        "el" => "έγγραφο",
        "hu" => "dokumentum",
        "ga" => "gaeilge",
        "it" => "documento",
        "lv" => "dokuments",
        "lt" => "dokumentas",
        "mt" => "malti",
        "pl" => "dokument",
        "pt" => "documento",
        "ro" => "document",
        "sk" => "dokument",
        "sl" => "dokument",
        "es" => "documento",
        "sv" => "dokument",
        _ => throw new ArgumentOutOfRangeException(nameof(language))
    };
}
