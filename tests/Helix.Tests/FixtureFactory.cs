using System.IO.Compression;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using SkiaSharp;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Helix.Tests;

internal static class FixtureFactory
{
    public static byte[] SimpleDocx(string text = "Quarterly revenue rose in the western region.")
    {
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document, true))
        {
            var main = document.AddMainDocumentPart();
            main.Document = new Document(new Body(
                new Paragraph(new Run(new Text(text))),
                new Table(
                    new TableRow(
                        new DocumentFormat.OpenXml.Wordprocessing.TableCell(new Paragraph(new Run(new Text("Region")))),
                        new DocumentFormat.OpenXml.Wordprocessing.TableCell(new Paragraph(new Run(new Text("Amount"))))),
                    new TableRow(
                        new DocumentFormat.OpenXml.Wordprocessing.TableCell(new Paragraph(new Run(new Text("West")))),
                        new DocumentFormat.OpenXml.Wordprocessing.TableCell(new Paragraph(new Run(new Text("42"))))))));
            main.Document.Save();
        }
        return stream.ToArray();
    }

    public static byte[] DocxWithExternalRelationship()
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

    public static byte[] ZipBomb()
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

    public static byte[] BornDigitalPdf(string text = "Invoice total is 128 dollars.")
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(UglyToad.PdfPig.Content.PageSize.Letter);
        page.AddText(text, 12, new PdfPoint(72, 700), font);
        page.AddText("Second line of the born digital page.", 12, new PdfPoint(72, 680), font);
        return builder.Build();
    }

    public static byte[] PdfWithJavaScript()
    {
        var body = BornDigitalPdf();
        var text = Encoding.Latin1.GetString(body);
        var injected = text.Replace("trailer", "<< /OpenAction << /S /JavaScript /JS (app.alert\\(1\\);) >> >>\ntrailer", StringComparison.Ordinal);
        if (injected == text)
        {
            injected = text + "\n/JavaScript /Launch\n";
        }
        return Encoding.Latin1.GetBytes(injected);
    }

    public static byte[] TextPng(string text = "HELIX")
    {
        using var bitmap = new SKBitmap(640, 200);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);
        using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
        using var font = new SKFont(SKTypeface.Default, 48);
        canvas.DrawText(text, 40, 120, SKTextAlign.Left, font, paint);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
