using Helix.Processing;

namespace Helix.Tests;

public class UnicodeTests
{
    [Fact]
    public void Fusion_accepts_unpaired_surrogates()
    {
        var text = "before\uD800after\uDC00";
        var bounds = new BoundingBox(0, 0, 100, 20);
        var a = Elements.create(ElementType.Paragraph, text, bounds, 0.8, Elements.source("native"));
        var b = Elements.create(ElementType.Paragraph, "before after", bounds, 0.7, Elements.source("ocr"));

        var fused = Fusion.fuse(
            new Fusion.Context(true, false, true),
            [new Fusion.Candidate(a, Fusion.Origin.Native), new Fusion.Candidate(b, Fusion.Origin.Ocr)]);

        Assert.NotEmpty(fused);
        Assert.Equal("before\uFFFDafter\uFFFD", Unicode.nfc(text));
    }

    [Fact]
    public void Normalization_preserves_valid_supplementary_characters_and_diacritics()
    {
        const string text = "Český 😀 Ελληνικά";
        Assert.Same(text, Unicode.sanitize(text));
        Assert.Equal("é", Unicode.nfc("e\u0301"));
    }
}
