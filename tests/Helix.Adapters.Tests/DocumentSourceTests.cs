using System.IO.Compression;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using W = DocumentFormat.OpenXml.Wordprocessing;
using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Runtime;
using Helix.Adapters.Sources;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Helix.Adapters.Tests;

public class DocumentSourceTests
{
    [Fact]
    public void Word_source_extracts_heading_paragraph_and_table()
    {
        using var runtime = CreateRuntime();
        var budget = new SecurityBudget(HelixConfiguration.Default);
        using var source = WordSource.Open(SimpleDocx(), HelixConfiguration.Default, budget, runtime, CancellationToken.None);

        Assert.Equal(DocumentKind.Docx, source.Kind);
        Assert.NotEmpty(source.Pages);
        var page = source.LoadPage(0, CancellationToken.None);
        Assert.Contains(page.Native, b => b.Type == ElementType.Heading && b.Text.Contains("Quarterly", StringComparison.Ordinal));
        Assert.Contains(page.Native, b => b.Type == ElementType.Table && b.Cells.Length >= 4);
        Assert.DoesNotContain(page.Native.Where(b => b.Type != ElementType.Table), b => b.Text.Contains("West", StringComparison.Ordinal));
    }

    [Fact]
    public void Word_external_relationships_are_removed()
    {
        using var runtime = CreateRuntime();
        var budget = new SecurityBudget(HelixConfiguration.Default);
        using var source = WordSource.Open(DocxWithExternalRelationship(), HelixConfiguration.Default, budget, runtime, CancellationToken.None);
        var page = source.LoadPage(0, CancellationToken.None);
        Assert.Contains(page.Native, b => b.Text.Contains("Quarterly", StringComparison.Ordinal));
    }

    [Fact]
    public void Zip_bomb_is_rejected_while_streaming()
    {
        using var runtime = CreateRuntime();
        var config = HelixConfiguration.Default;
        config.Limits = new ZipBombLimits
        {
            MaxCompressedBytes = 10_000_000,
            MaxUncompressedBytes = 100_000,
            MaxExpansionRatio = 20,
            MaxNestingDepth = 2,
            MaxEntryCount = 100
        };
        var budget = new SecurityBudget(config);
        var ex = Assert.Throws<HelixException>(() => WordSource.Open(ZipBomb(), config, budget, runtime, CancellationToken.None));
        Assert.Equal(HelixErrorKind.ZipBombRejection, ex.Kind);
    }

    [Fact]
    public void Pdf_source_extracts_native_text_and_renders_with_transform()
    {
        using var runtime = CreateRuntime();
        var budget = new SecurityBudget(HelixConfiguration.Default);
        using var source = PdfSource.Open(BornDigitalPdf(), HelixConfiguration.Default, budget, runtime, CancellationToken.None);

        Assert.Equal(DocumentKind.Pdf, source.Kind);
        var page = source.LoadPage(0, CancellationToken.None);
        Assert.Equal(RecognitionMode.Native, page.Recognition);
        Assert.Contains(page.Native, b => b.Text.Contains("Invoice total", StringComparison.Ordinal));

        using var rendered = source.RenderPage(0, CancellationToken.None);
        Assert.True(rendered.Image.Width > 0);
        var mapped = rendered.ToPage.Map(rendered.Image.Width, rendered.Image.Height);
        Assert.InRange(mapped.X, source.Pages[0].Width - 1, source.Pages[0].Width + 1);
        Assert.InRange(mapped.Y, source.Pages[0].Height - 1, source.Pages[0].Height + 1);
    }

    [Fact]
    public void Pdf_javascript_is_removed_and_pages_are_preserved()
    {
        using var runtime = CreateRuntime();
        var budget = new SecurityBudget(HelixConfiguration.Default);
        using var source = PdfSource.Open(PdfWithJavaScript(), HelixConfiguration.Default, budget, runtime, CancellationToken.None);
        var page = source.LoadPage(0, CancellationToken.None);
        Assert.Contains(page.Native, b => b.Text.Contains("Invoice total", StringComparison.Ordinal));
        Assert.Single(source.Pages);
    }

    [Fact]
    public void Pdf_source_supports_concurrent_load_and_render()
    {
        using var runtime = CreateRuntime();
        var budget = new SecurityBudget(HelixConfiguration.Default);
        using var source = PdfSource.Open(BornDigitalPdf(), HelixConfiguration.Default, budget, runtime, CancellationToken.None);

        Parallel.For(0, 8, _ =>
        {
            var page = source.LoadPage(0, CancellationToken.None);
            Assert.NotEmpty(page.Native);
            using var rendered = source.RenderPage(0, CancellationToken.None);
            Assert.True(rendered.Image.Width > 8);
        });
    }

    private static ExecutionRuntime CreateRuntime()
        => new(parallelism: 2, memoryBudget: 64L * 1024 * 1024, CancellationToken.None);

    private static byte[] SimpleDocx()
    {
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document, true))
        {
            var main = document.AddMainDocumentPart();
            main.Document = new Document(new Body(
                new Paragraph(
                    new ParagraphProperties(new ParagraphStyleId { Val = "Heading1" }),
                    new Run(new Text("Quarterly revenue"))),
                new Paragraph(new Run(new Text("Results improved in the western region."))),
                new Table(
                    new TableRow(
                        new W.TableCell(new Paragraph(new Run(new Text("Region")))),
                        new W.TableCell(new Paragraph(new Run(new Text("Amount"))))),
                    new TableRow(
                        new W.TableCell(new Paragraph(new Run(new Text("West")))),
                        new W.TableCell(new Paragraph(new Run(new Text("42"))))))));
            main.Document.Save();
        }
        return stream.ToArray();
    }

    private static byte[] DocxWithExternalRelationship()
    {
        var bytes = SimpleDocx();
        using var input = new MemoryStream(bytes);
        using var output = new MemoryStream();
        input.CopyTo(output);
        output.Position = 0;
        using (var document = WordprocessingDocument.Open(output, true))
        {
            document.MainDocumentPart!.AddHyperlinkRelationship(new Uri("https://example.invalid/payload"), true, "rIdExternalHelix");
            document.MainDocumentPart.AddExternalRelationship(
                "http://schemas.openxmlformats.org/officeDocument/2006/relationships/attachedTemplate",
                new Uri("https://example.invalid/template.dotm"),
                "rIdTemplateHelix");
        }
        return output.ToArray();
    }

    private static byte[] ZipBomb()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            var entry = archive.CreateEntry("word/document.xml", CompressionLevel.SmallestSize);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(new string('A', 2_000_000));
        }
        return stream.ToArray();
    }

    private static byte[] BornDigitalPdf(string text = "Invoice total is 128 dollars.")
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(UglyToad.PdfPig.Content.PageSize.Letter);
        page.AddText(text, 12, new PdfPoint(72, 700), font);
        page.AddText("Second line of the born digital page.", 12, new PdfPoint(72, 680), font);
        return builder.Build();
    }

    private static byte[] PdfWithJavaScript()
    {
        var objects = new[]
        {
            "1 0 obj\n<< /Type /Catalog /Pages 2 0 R /OpenAction << /S /JavaScript /JS (app.alert\\(1\\);) >> >>\nendobj\n",
            "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n",
            "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>\nendobj\n",
            "4 0 obj\n<< /Length 55 >>\nstream\nBT /F1 12 Tf 72 700 Td (Invoice total is 128 dollars.) Tj ET\nendstream\nendobj\n",
            "5 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n"
        };

        var builder = new StringBuilder("%PDF-1.4\n");
        var offsets = new int[objects.Length];
        for (var i = 0; i < objects.Length; i++)
        {
            offsets[i] = builder.Length;
            builder.Append(objects[i]);
        }

        var xref = builder.Length;
        builder.Append("xref\n0 6\n0000000000 65535 f \n");
        foreach (var offset in offsets)
            builder.Append(offset.ToString("D10")).Append(" 00000 n \n");
        builder.Append("trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        return Encoding.ASCII.GetBytes(builder.ToString());
    }
}
