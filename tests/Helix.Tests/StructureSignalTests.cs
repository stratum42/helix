using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Helix;
using Helix.Adapters.Language;
using Helix.Processing;

namespace Helix.Tests;

public class StructureSignalTests
{
    [Fact]
    public async Task Word_records_indent_and_italic()
    {
        using var stream = new MemoryStream(IndentedItalicDocx());
        var result = await new HelixExtractor().ExtractAsync(stream, HelixConfiguration.Default);
        Assert.True(result.Succeeded, result.Error?.Message);
        var block = result.Document.Pages.SelectMany(p => p.Blocks).First(b => b.Text.Contains("Indented clause", StringComparison.Ordinal));
        Assert.True(block.TextContent.IndentLevel >= 1);
        Assert.Contains(block.TextContent.Lines.SelectMany(l => l.Spans), span => span.Formatting.Italic);
    }

    [Fact]
    public async Task Word_keeps_inline_and_displayed_formulas()
    {
        using var stream = new MemoryStream(FormulaDocx());
        var result = await new HelixExtractor().ExtractAsync(stream, HelixConfiguration.Default);
        Assert.True(result.Succeeded, result.Error?.Message);
        var blocks = result.Document.Pages.SelectMany(p => p.Blocks).ToArray();
        Assert.Contains(blocks, b => b.Text.Contains("E=mc^2", StringComparison.Ordinal) || b.Text.Contains("E=mc", StringComparison.Ordinal));
        Assert.Contains(blocks, b => b.Type == ElementType.Formula && b.Formula is not null && b.Formula.Displayed);
    }

    [Fact]
    public async Task Word_numbered_list_keeps_rendered_labels()
    {
        using var stream = new MemoryStream(NumberedDocx());
        var result = await new HelixExtractor().ExtractAsync(stream, HelixConfiguration.Default);
        Assert.True(result.Succeeded, result.Error?.Message);
        var items = result.Document.Pages.SelectMany(p => p.Blocks).SelectMany(b => b.Children ?? []).Where(b => b.Type == ElementType.ListItem).ToArray();
        Assert.Contains(items, item => item.Text.StartsWith("1.", StringComparison.Ordinal));
        Assert.Contains(items, item => item.Text.StartsWith("2.", StringComparison.Ordinal));
    }

    [Fact]
    public void Roman_and_bullet_markers_are_list_items()
    {
        Assert.True(ListMarkers.IsOrdered("iv. Fourth clause"));
        Assert.True(ListMarkers.IsOrdered("(iii) Third clause"));
        Assert.True(ListMarkers.IsListItem("▪ Square bullet"));
        Assert.True(ListMarkers.IsListItem("◦ Open bullet"));
        Assert.False(ListMarkers.IsOrdered("▪ Square bullet"));
    }

    [Fact]
    public void Emphasized_line_and_sigil_open_subsections()
    {
        var italic = Text("p1-e1", ElementType.Paragraph, "Liability", 1, italic: true);
        var body = Text("p1-e2", ElementType.Paragraph, "The operator keeps the record.", 2, italic: false);
        var indented = Text("p1-e3", ElementType.Paragraph, "The record names the route.", 3, italic: false);
        indented.TextContent.IndentLevel = 1;
        var units = StructuralUnits.buildDocument(128000, [Page(italic, body, indented)]);
        var subsection = Assert.Single(units, unit => unit.Id == "p1-e1:section");
        Assert.Contains("Liability", subsection.Text);
        Assert.Contains("The operator keeps the record.", subsection.Text);
        Assert.Contains("The record names the route.", subsection.Text);

        var sigil = Text("p1-e4", ElementType.Paragraph, "¶ 4 Notice", 1, italic: false);
        var notice = Text("p1-e5", ElementType.Paragraph, "Notice must be written.", 2, italic: false);
        var clause = Text("p1-e6", ElementType.ListItem, "(a) The notice names the parties.", 3, italic: false);
        var marked = StructuralUnits.buildDocument(128000, [Page(sigil, notice, clause)]);
        var opened = Assert.Single(marked, unit => unit.Id == "p1-e4:section");
        Assert.Contains("¶ 4 Notice", opened.Text);
        Assert.Contains("(a) The notice names the parties.", opened.Text);
        Assert.DoesNotContain(marked, unit => unit.Id == "p1-e6:section");
    }

    [Fact]
    public void Indented_body_paragraph_does_not_open_a_subsection()
    {
        var first = Text("p1-e1", ElementType.Paragraph, "The operator keeps the record.", 1, italic: false);
        var second = Text("p1-e2", ElementType.Paragraph, "The record names the route.", 2, italic: false);
        second.TextContent.IndentLevel = 1;
        var units = StructuralUnits.buildDocument(128000, [Page(first, second)]);
        Assert.DoesNotContain(units, unit => unit.Id.EndsWith(":section", StringComparison.Ordinal));
    }

    [Fact]
    public void Formula_stays_whole_when_a_paragraph_is_split()
    {
        var text = "The energy relation is $E = mc^2.$ and the surrounding sentence continues with more words.";
        var page = Page(Text("p1-e1", ElementType.Paragraph, text, 1, italic: false));
        var units = StructuralUnits.build(12, page);
        Assert.Contains(units, unit => unit.Text.Contains("$E = mc^2.$", StringComparison.Ordinal));
        Assert.DoesNotContain(units, unit => unit.Text.Contains("$E =", StringComparison.Ordinal) && !unit.Text.Contains("mc^2.$", StringComparison.Ordinal));
    }

    [Fact]
    public void Plain_text_does_not_gain_emphasis_or_formula_flags()
    {
        var block = Text("p1-e1", ElementType.Paragraph, "Plain sentence.", 1, italic: false);
        Assert.All(block.TextContent.Lines.SelectMany(l => l.Spans), span =>
        {
            Assert.False(span.Formatting.Italic);
            Assert.False(span.Formatting.Underline);
        });
        Assert.Null(block.Formula);
    }

    private static Page Page(params Block[] blocks) => new() { Number = 1, Width = 600, Height = 800, Blocks = blocks };

    private static Block Text(string id, ElementType type, string text, int order, bool italic)
    {
        var block = Elements.create(type, text, new BoundingBox { X = 0, Y = 0, Width = 10, Height = 10 }, 1, Elements.source("test"));
        block.Id = id;
        block.ReadingOrder = order;
        block.TextContent = new TextContent
        {
            Level = 0,
            IndentLevel = 0,
            Language = "",
            IsHandwritten = false,
            Lines =
            [
                new TextLine
                {
                    Text = text,
                    Bounds = block.Bounds,
                    Confidence = 1,
                    Spans =
                    [
                        new TextSpan
                        {
                            Text = text,
                            Bounds = block.Bounds,
                            Confidence = 1,
                            Provenance = block.Provenance,
                            Formatting = new TextFormatting { Italic = italic, Bold = false, Underline = false, FontName = "", FontSize = 0 }
                        }
                    ]
                }
            ]
        };
        return block;
    }

    private static byte[] IndentedItalicDocx()
    {
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document, true))
        {
            var main = document.AddMainDocumentPart();
            var run = new Run(new RunProperties(new Italic()), new Text("Indented clause"));
            var paragraph = new Paragraph(new ParagraphProperties(new Indentation { Left = "720" }), run);
            main.Document = new Document(new Body(
                new Paragraph(new Run(new Text("This born digital paragraph keeps the page on the native text path."))),
                paragraph));
            main.Document.Save();
        }
        return stream.ToArray();
    }

    private static byte[] FormulaDocx()
    {
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document, true))
        {
            var main = document.AddMainDocumentPart();
            var inline = new Paragraph(
                new Run(new Text("Energy ")),
                MathParagraph("E=mc^2", displayed: false),
                new Run(new Text(" holds.")));
            var displayed = new Paragraph(MathParagraph("a^2+b^2=c^2", displayed: true));
            main.Document = new Document(new Body(inline, displayed));
            main.Document.Save();
        }
        return stream.ToArray();
    }

    private static OpenXmlElement MathParagraph(string text, bool displayed)
    {
        var math = new DocumentFormat.OpenXml.Math.OfficeMath(new DocumentFormat.OpenXml.Math.Run(new DocumentFormat.OpenXml.Math.Text(text)));
        return displayed ? new DocumentFormat.OpenXml.Math.Paragraph(math) : math;
    }

    private static byte[] NumberedDocx()
    {
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document, true))
        {
            var main = document.AddMainDocumentPart();
            var numbering = main.AddNewPart<NumberingDefinitionsPart>();
            numbering.Numbering = new Numbering(
                new AbstractNum(
                    new Level(
                        new StartNumberingValue { Val = 1 },
                        new NumberingFormat { Val = NumberFormatValues.Decimal },
                        new LevelText { Val = "%1." })
                    { LevelIndex = 0 })
                { AbstractNumberId = 1 },
                new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 1 });
            Paragraph Item(string text) => new(
                new ParagraphProperties(new NumberingProperties(new NumberingLevelReference { Val = 0 }, new NumberingId { Val = 1 })),
                new Run(new Text(text)));
            main.Document = new Document(new Body(Item("First item"), Item("Second item")));
            main.Document.Save();
        }
        return stream.ToArray();
    }
}
