using System.Text;
using Helix;
using Helix.Adapters.Language;
using Helix.Processing;

namespace Helix.Tests;

public class TextAnalysisTests
{
    private static readonly string[] Languages =
    [
        "bg", "hr", "cs", "da", "nl", "en", "et", "fi", "fr", "de", "el", "hu",
        "ga", "it", "lv", "lt", "mt", "pl", "pt", "ro", "sk", "sl", "es", "sv"
    ];

    private static readonly ILexicon SharedLexicon = LexiconFactory.Create(HelixConfiguration.Default);

    [Fact]
    public void Paragraph_and_heading_become_separate_units()
    {
        var page = PageOf(
            TextBlock("p1-e1", ElementType.Heading, "Quarterly summary", 1),
            TextBlock("p1-e2", ElementType.Paragraph, "Revenue rose in every region.", 2));

        var units = StructuralUnits.build(512, page);

        Assert.Equal(2, units.Length);
        Assert.Equal(ElementType.Heading, units[0].Kind);
        Assert.Equal("Quarterly summary", units[0].Text);
        Assert.Equal("p1-e1", units[0].ElementId);
        Assert.Equal(ElementType.Paragraph, units[1].Kind);
        Assert.Equal("Revenue rose in every region.", units[1].Text);
        Assert.All(units, unit => Assert.True(unit.TokenEstimate > 0));
        Assert.All(units, unit => Assert.Empty(unit.Vector));
    }

    [Fact]
    public void List_emits_items_without_repeating_the_parent_text()
    {
        var first = TextBlock("p1-e2", ElementType.ListItem, "North warehouse", 1);
        var second = TextBlock("p1-e3", ElementType.ListItem, "South warehouse", 2);
        var list = TextBlock("p1-e1", ElementType.UnorderedList, "North warehouse\nSouth warehouse", 1);
        list.Children = [first, second];
        var page = PageOf(list);

        var units = StructuralUnits.build(512, page);

        Assert.Equal(["North warehouse", "South warehouse"], units.Select(u => u.Text).ToArray());
        Assert.All(units, unit => Assert.Equal(ElementType.ListItem, unit.Kind));
        Assert.DoesNotContain(units, unit => unit.Text.Contains("North warehouse\nSouth warehouse", StringComparison.Ordinal));
    }

    [Fact]
    public void Nested_table_emits_cells_with_header_labels()
    {
        var nested = TextBlock("p1-e4", ElementType.Table, "SKU\nA-1", 1);
        nested.Cells =
        [
            Cell(0, 0, "SKU", header: true),
            Cell(1, 0, "A-1", header: false)
        ];
        var outer = TextBlock("p1-e1", ElementType.Table, "Region\tSales\nWest\tnested", 1);
        outer.Cells =
        [
            Cell(0, 0, "Region", header: true),
            Cell(0, 1, "Sales", header: true),
            Cell(1, 0, "West", header: false),
            Cell(1, 1, "nested", header: false, nested)
        ];
        var page = PageOf(outer);

        var units = StructuralUnits.build(512, page);
        var texts = units.Select(u => u.Text).ToArray();

        Assert.Contains(texts, text => text.Contains("West", StringComparison.Ordinal) && text.Contains("Region", StringComparison.Ordinal));
        Assert.Contains(texts, text => text.Contains("A-1", StringComparison.Ordinal));
        Assert.Contains(texts, text => text.Contains("SKU", StringComparison.Ordinal));
        Assert.DoesNotContain(units, unit => unit.ElementId == "p1-e1");
        Assert.Contains(units, unit => unit.ElementId.StartsWith("p1-e1-r", StringComparison.Ordinal));
        Assert.Contains(units, unit => unit.ElementId.StartsWith("p1-e4-r", StringComparison.Ordinal));
    }

    [Fact]
    public void Form_emits_label_value_fields()
    {
        var form = TextBlock("p1-e1", ElementType.Form, "Name: Ada\nRole: Analyst", 1);
        form.Form = new FormContent
        {
            Name = "intake",
            Fields =
            [
                Field("p1-e1-f1", "Name", "Ada"),
                Field("p1-e1-f2", "Role", "Analyst")
            ]
        };
        var page = PageOf(form);

        var units = StructuralUnits.build(512, page);

        Assert.Equal(["Name: Ada", "Role: Analyst"], units.Select(u => u.Text).ToArray());
        Assert.All(units, unit => Assert.Equal(ElementType.FormField, unit.Kind));
        Assert.Equal("p1-e1-f1", units[0].ElementId);
    }

    [Fact]
    public void Chart_emits_overview_and_series_text()
    {
        var chart = TextBlock("p1-e1", ElementType.Chart, "Headcount", 1);
        chart.Chart = new ChartInfo
        {
            ChartType = "bar",
            Title = "Headcount",
            XAxis = new ChartAxis { Title = "Team", Unit = "", Minimum = null, Maximum = null },
            YAxis = new ChartAxis { Title = "People", Unit = "", Minimum = null, Maximum = null },
            Legend = ["Ops"],
            Series =
            [
                new ChartSeries
                {
                    Name = "Ops",
                    Points =
                    [
                        new ChartPoint
                        {
                            Category = "Q1",
                            X = null,
                            Y = 12,
                            Label = "12",
                            ValueKind = ChartValueKind.Exact,
                            Confidence = 1,
                            Bounds = Box(),
                            Provenance = Elements.source("test")
                        }
                    ]
                }
            ]
        };
        var page = PageOf(chart);

        var units = StructuralUnits.build(512, page);

        Assert.Contains(units, unit => unit.Text.Contains("Headcount", StringComparison.Ordinal));
        Assert.Contains(units, unit => unit.ElementId == "p1-e1-s1" && unit.Text.Contains("Q1=12", StringComparison.Ordinal));
        Assert.All(units, unit => Assert.Equal(ElementType.Chart, unit.Kind));
    }

    [Fact]
    public void Diagram_emits_nodes_and_edges()
    {
        var diagram = TextBlock("p1-e1", ElementType.Diagram, "Start, Review", 1);
        diagram.Diagram = new DiagramContent
        {
            Nodes =
            [
                new DiagramNode { Id = "n1", Label = "Start", Bounds = Box(), Confidence = 1, Provenance = Elements.source("test") },
                new DiagramNode { Id = "n2", Label = "Review", Bounds = Box(), Confidence = 1, Provenance = Elements.source("test") }
            ],
            Edges =
            [
                new DiagramEdge { From = "n1", To = "n2", Label = "next", Directed = true, Confidence = 1, Provenance = Elements.source("test") }
            ]
        };
        var page = PageOf(diagram);

        var units = StructuralUnits.build(512, page);

        Assert.Contains(units, unit => unit.ElementId == "n1" && unit.Text == "Start");
        Assert.Contains(units, unit => unit.ElementId == "n2" && unit.Text == "Review");
        Assert.Contains(units, unit => unit.Text.Contains("n1 -> n2", StringComparison.Ordinal) && unit.Text.Contains("next", StringComparison.Ordinal));
    }

    [Fact]
    public void Picture_includes_interpretation_and_child_text_without_image_bytes()
    {
        var child = TextBlock("p1-e2", ElementType.Paragraph, "Serial 19-44", 1);
        var picture = TextBlock("p1-e1", ElementType.Picture, "embedded-image", 1);
        picture.Interpretation = "A stamped shipping label.";
        picture.Children = [child];
        picture.Image = new ImageContent
        {
            Data = "PNG-BYTES-SHOULD-NOT-APPEAR"u8.ToArray(),
            MediaType = "image/png",
            Width = 8,
            Height = 8,
            AlternativeText = "shipping label"
        };
        var page = PageOf(picture);

        var units = StructuralUnits.build(512, page);
        var joined = string.Join("\n", units.Select(u => u.Text));

        Assert.Contains("A stamped shipping label.", joined);
        Assert.Contains("Serial 19-44", joined);
        Assert.Contains("shipping label", joined);
        Assert.DoesNotContain("PNG-BYTES-SHOULD-NOT-APPEAR", joined);
        Assert.DoesNotContain(Convert.ToBase64String(picture.Image.Data), joined);
    }

    [Fact]
    public void Long_paragraph_stays_one_unit_below_the_context_limit()
    {
        var text = string.Join(" ", Enumerable.Repeat("The operator shall retain the consignment record.", 80));
        var page = PageOf(TextBlock("p1-e1", ElementType.Paragraph, text, 1));

        var units = StructuralUnits.build(128000, page);

        Assert.Single(units);
        Assert.Equal(text, units[0].Text);
        Assert.True(units[0].TokenEstimate > 512);
        Assert.Equal(1, units[0].PartCount);
    }

    [Fact]
    public void Legal_subsection_is_embedded_whole_and_stops_at_the_next_article()
    {
        var article = TextBlock("p1-e1", ElementType.Heading, "Article 12. Liability", 1);
        var first = TextBlock("p1-e2", ElementType.Paragraph, "The operator shall keep the consignment record for five years.", 2);
        var second = TextBlock("p1-e3", ElementType.Paragraph, "The record must identify the goods, the route, and the receiving party.", 3);
        var next = TextBlock("p1-e4", ElementType.Heading, "Article 13. Appeals", 4);
        var appeal = TextBlock("p1-e5", ElementType.Paragraph, "An appeal may be filed within thirty days.", 5);
        var pages = new[]
        {
            PageOf(article, first, second),
            new Page { Number = 2, Width = 600, Height = 800, Blocks = [next, appeal] }
        };

        var units = StructuralUnits.buildDocument(128000, pages);
        var subsection = Assert.Single(units, unit => unit.Id == "p1-e1:section");

        Assert.Contains("Article 12. Liability", subsection.Text);
        Assert.Contains("The operator shall keep the consignment record for five years.", subsection.Text);
        Assert.Contains("The record must identify the goods, the route, and the receiving party.", subsection.Text);
        Assert.DoesNotContain("Article 13. Appeals", subsection.Text);
        Assert.DoesNotContain("An appeal may be filed within thirty days.", subsection.Text);
        Assert.Equal(1, subsection.PartCount);
        Assert.Contains(units, unit => unit.Text == first.Text && unit.PartCount == 1);
        Assert.Contains(units, unit => unit.Text == second.Text && unit.PartCount == 1);

        var later = Assert.Single(units, unit => unit.Id == "p1-e4:section");
        Assert.Contains("Article 13. Appeals", later.Text);
        Assert.Contains("An appeal may be filed within thirty days.", later.Text);
        Assert.DoesNotContain("Article 12. Liability", later.Text);
    }

    [Theory]
    [InlineData("Article 12. Liability", "The operator shall keep the consignment record for five years.", "Article 13. Appeals")]
    [InlineData("Artikel 12. Haftung", "Der Betreiber bewahrt die Aufzeichnung fünf Jahre auf.", "Artikel 13. Rechtsbehelf")]
    [InlineData("Άρθρο 12. Ευθύνη", "Ο φορέας διατηρεί το αρχείο για πέντε έτη.", "Άρθρο 13. Προσφυγή")]
    public void Paragraph_typed_legal_opener_embeds_the_subsection_whole(string opener, string body, string next)
    {
        var article = TextBlock("p1-e1", ElementType.Paragraph, opener, 1);
        var paragraph = TextBlock("p1-e2", ElementType.Paragraph, body, 2);
        var following = TextBlock("p1-e3", ElementType.Paragraph, next, 3);
        var appeal = TextBlock("p1-e4", ElementType.Paragraph, "The next division starts here.", 4);
        var page = PageOf(article, paragraph, following, appeal);

        var units = StructuralUnits.buildDocument(128000, [page]);
        var subsection = Assert.Single(units, unit => unit.Id == "p1-e1:section");

        Assert.Contains(opener, subsection.Text);
        Assert.Contains(body, subsection.Text);
        Assert.DoesNotContain(next, subsection.Text);
        Assert.Equal(1, subsection.PartCount);
        Assert.Contains(units, unit => unit.Text == body && unit.PartCount == 1);
        Assert.Equal(ElementType.Paragraph, article.Type);
    }

    [Fact]
    public void Unnumbered_paragraph_does_not_start_a_subsection()
    {
        var first = TextBlock("p1-e1", ElementType.Paragraph, "The operator shall keep the consignment record.", 1);
        var second = TextBlock("p1-e2", ElementType.Paragraph, "The record identifies the goods and the route.", 2);
        var units = StructuralUnits.buildDocument(128000, [PageOf(first, second)]);

        Assert.DoesNotContain(units, unit => unit.Id.EndsWith(":section", StringComparison.Ordinal));
    }

    [Fact]
    public void Oversized_paragraph_splits_on_sentence_boundaries()
    {
        var text = "First sentence stays intact. Second sentence also stays intact.";
        var page = PageOf(TextBlock("p1-e1", ElementType.Paragraph, text, 1));

        var units = StructuralUnits.build(20, page);

        Assert.True(units.Length >= 2);
        Assert.All(units, unit => Assert.Equal("p1-e1", unit.ElementId));
        Assert.Equal(units.Length, units[0].PartCount);
        Assert.Contains(units, unit => unit.Text.Contains("First sentence stays intact.", StringComparison.Ordinal));
        Assert.Contains(units, unit => unit.Text.Contains("Second sentence also stays intact.", StringComparison.Ordinal));
        Assert.DoesNotContain(units, unit => unit.Text.Contains("First sentence stays intact. Second", StringComparison.Ordinal));
    }

    [Fact]
    public void Split_does_not_break_protected_tokens_or_graphemes()
    {
        var email = "accounts@example.com";
        var grapheme = "e\u0301clair";
        var page = PageOf(TextBlock("p1-e1", ElementType.Paragraph, $"Write to {email} about {grapheme} today.", 1));

        var units = StructuralUnits.build(12, page);
        var joined = string.Join("|", units.Select(u => u.Text));

        Assert.Contains(email, joined);
        Assert.DoesNotContain(units, unit => unit.Text.Contains("accounts@", StringComparison.Ordinal) && !unit.Text.Contains(email, StringComparison.Ordinal));
        Assert.Contains(units, unit => unit.Text.Contains("e\u0301", StringComparison.Ordinal) || unit.Text.Contains("éclair", StringComparison.Ordinal));
        Assert.DoesNotContain(units, unit => unit.Text == "\u0301clair" || unit.Text.StartsWith('\u0301'));
    }

    [Fact]
    public void Single_oversized_token_splits_on_grapheme_boundaries()
    {
        var token = string.Concat(Enumerable.Repeat("e\u0301", 12));
        var page = PageOf(TextBlock("p1-e1", ElementType.Paragraph, token, 1));

        var units = StructuralUnits.build(2, page);

        Assert.True(units.Length > 1);
        Assert.All(units, unit =>
        {
            Assert.False(unit.Text.StartsWith('\u0301'));
            Assert.DoesNotContain('\u0301', unit.Text);
        });
        Assert.Equal(token.Normalize(NormalizationForm.FormC), string.Concat(units.Select(u => u.Text)));
    }

    [Theory]
    [MemberData(nameof(LanguageCases))]
    public void Lexer_recognizes_a_dictionary_word_in_each_supported_language(string language, string word)
    {
        var config = HelixConfiguration.Default;
        config.Languages = [language];
        var page = PageOf(TextBlock("p1-e1", ElementType.Paragraph, word + " 12", 1, language));

        var lexemes = Lexer.analyze(SharedLexicon, config, page);

        Assert.Contains(lexemes, lexeme => lexeme.Normalized == word && lexeme.InDictionary && lexeme.Language == language);
        Assert.Contains(lexemes, lexeme => lexeme.Kind == LexemeKind.Number && lexeme.Surface == "12");
    }

    [Fact]
    public void Lexer_keeps_protected_tokens_intact()
    {
        var config = HelixConfiguration.Default;
        config.Languages = ["en"];
        var text = "Invoice 2024-03-15 total 1,234.50 mail billing@example.com at https://helix.example/docs id UTF_8 code A12.";
        var page = PageOf(TextBlock("p1-e1", ElementType.Paragraph, text, 1, "en"));

        var lexemes = Lexer.analyze(SharedLexicon, config, page);

        Assert.Contains(lexemes, l => l.Kind == LexemeKind.Date && l.Surface == "2024-03-15");
        Assert.Contains(lexemes, l => l.Kind == LexemeKind.Number && l.Surface == "1,234.50");
        Assert.Contains(lexemes, l => l.Kind == LexemeKind.Email && l.Surface == "billing@example.com");
        Assert.Contains(lexemes, l => l.Kind == LexemeKind.Url && l.Surface == "https://helix.example/docs");
        Assert.Contains(lexemes, l => l.Kind == LexemeKind.Identifier && l.Surface == "UTF_8");
        Assert.Contains(lexemes, l => l.Kind == LexemeKind.Identifier && l.Surface == "A12");
        Assert.Contains(lexemes, l => l.Normalized == "invoice" && l.InDictionary);
    }

    [Fact]
    public void Lexer_splits_an_unambiguous_compound_and_keeps_an_ambiguous_one()
    {
        var config = HelixConfiguration.Default;
        config.Languages = ["de"];
        var page = PageOf(TextBlock("p1-e1", ElementType.Paragraph, "Lebensversicherung Dampfschiff", 1, "de"));

        var lexemes = Lexer.analyze(SharedLexicon, config, page);
        var unique = Assert.Single(lexemes, l => l.Normalized == "lebensversicherung");
        var ambiguous = Assert.Single(lexemes, l => l.Normalized == "dampfschiff");

        Assert.Equal(["lebens", "versicherung"], unique.Components);
        Assert.True(unique.InDictionary);
        Assert.Empty(ambiguous.Components);
        Assert.True(ambiguous.InDictionary);
    }

    [Fact]
    public void Trigrams_stay_inside_each_structural_unit()
    {
        var page = PageOf(
            TextBlock("p1-e1", ElementType.Paragraph, "abcd", 1),
            TextBlock("p1-e2", ElementType.Paragraph, "wxyz", 2));

        var trigrams = Trigrams.generate(page);

        Assert.Equal(["abc", "bcd"], trigrams.Where(t => t.ElementId == "p1-e1").Select(t => t.Value).ToArray());
        Assert.Equal(["wxy", "xyz"], trigrams.Where(t => t.ElementId == "p1-e2").Select(t => t.Value).ToArray());
        Assert.DoesNotContain(trigrams, t => t.Value is "cdw" or "dwx");
        Assert.Equal(0, trigrams.First(t => t.Value == "abc").Start);
        Assert.Equal(1, trigrams.First(t => t.Value == "bcd").Start);
    }

    [Fact]
    public void Trigrams_normalize_to_nfc_lowercase_and_use_scalars()
    {
        var decomposed = "Cafe\u0301";
        var page = PageOf(TextBlock("p1-e1", ElementType.Paragraph, decomposed, 1));

        var trigrams = Trigrams.generate(page);

        Assert.Contains(trigrams, t => t.Value == "caf");
        Assert.Contains(trigrams, t => t.Value == "afé");
        Assert.DoesNotContain(trigrams, t => t.Value.Contains('\u0301'));
    }

    [Fact]
    public void Invalid_unicode_is_replaced_before_units_lexemes_and_trigrams()
    {
        var broken = "doc\uD800ument";
        var page = PageOf(TextBlock("p1-e1", ElementType.Paragraph, broken, 1, "en"));
        var config = HelixConfiguration.Default;
        config.Languages = ["en"];

        var units = StructuralUnits.build(512, page);
        var lexemes = Lexer.analyze(SharedLexicon, config, page);
        var trigrams = Trigrams.generate(page);

        Assert.Single(units);
        Assert.DoesNotContain('\uD800', units[0].Text);
        Assert.Contains('\uFFFD', units[0].Text);
        Assert.All(lexemes, lexeme => Assert.DoesNotContain('\uD800', lexeme.Surface));
        Assert.All(trigrams, trigram => Assert.DoesNotContain('\uD800', trigram.Value));
        Assert.NotEmpty(trigrams);
    }

    public static IEnumerable<object[]> LanguageCases()
    {
        foreach (var language in Languages)
            yield return [language, Sample(language)];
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

    private static Page PageOf(params Block[] blocks) => new()
    {
        Number = 1,
        Width = 600,
        Height = 800,
        Blocks = blocks
    };

    private static Block TextBlock(string id, ElementType type, string text, int order, string language = "")
    {
        var block = Elements.create(type, text, Box(), 1, Elements.source("test"));
        block.Id = id;
        block.ReadingOrder = order;
        if (!string.IsNullOrEmpty(language))
            block.Provenance.Language = language;
        return block;
    }

    private static TableCell Cell(int row, int column, string text, bool header, Block? nested = null) => new()
    {
        Row = row,
        Column = column,
        RowSpan = 1,
        ColumnSpan = 1,
        IsHeader = header,
        Text = text,
        Confidence = 1,
        Bounds = Box(),
        Provenance = Elements.source("test"),
        Content = nested is null ? [] : [nested]
    };

    private static FormField Field(string id, string label, string value) => new()
    {
        Id = id,
        Name = label,
        Label = label,
        FieldType = FormFieldType.Text,
        Value = value,
        Options = [],
        Selected = null,
        IsEmpty = false,
        Bounds = Box(),
        LabelBounds = Box(),
        Confidence = 1,
        Provenance = Elements.source("test")
    };

    private static BoundingBox Box() => new() { X = 0, Y = 0, Width = 10, Height = 10 };
}
