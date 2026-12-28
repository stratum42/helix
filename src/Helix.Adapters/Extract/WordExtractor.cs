using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Drawing.Charts;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using OfficeIMO.Word;

namespace Helix.Adapters.Extract;

public static class WordExtractor
{
    public static RawDocument Extract(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var package = WordprocessingDocument.Open(stream, false);
        var main = package.MainDocumentPart ?? throw new AdapterException(AdapterFailureKind.Internal, "Word main part missing.");
        var body = main.Document?.Body ?? throw new AdapterException(AdapterFailureKind.Internal, "Word body missing.");

        // OfficeIMO confirms the sanitized package loads through the higher-level reader.
        using (var confirm = new MemoryStream(bytes, writable: false))
        using (var office = WordDocument.Load(confirm))
        {
            _ = office.Paragraphs.Count;
        }

        var pages = new List<RawPage>();
        var current = NewPage(1);
        double cursorY = 36;
        const double pageWidth = 612;
        const double pageHeight = 792;
        const double left = 54;
        const double contentWidth = 504;

        foreach (var element in body.ChildElements)
        {
            if (element is Paragraph paragraph)
            {
                if (paragraph.ParagraphProperties?.Elements<PageBreakBefore>().Any() == true
                    || paragraph.Descendants<Break>().Any(b => b.Type?.Value == BreakValues.Page))
                {
                    if (current.Blocks.Count > 0)
                    {
                        pages.Add(current);
                        current = NewPage(pages.Count + 1);
                        cursorY = 36;
                    }
                }

                var text = string.Concat(paragraph.Descendants<Text>().Select(t => t.Text));
                if (!string.IsNullOrWhiteSpace(text))
                {
                    var height = 16;
                    current.Blocks.Add(new RawBlock
                    {
                        Kind = "text",
                        Text = text.Trim(),
                        Bounds = new Box { X = left, Y = cursorY, Width = contentWidth, Height = height },
                        Confidence = 1,
                        Source = "native-word"
                    });
                    cursorY += height + 4;
                }

                foreach (var drawing in paragraph.Descendants<DocumentFormat.OpenXml.Wordprocessing.Drawing>())
                {
                    var image = TryReadImage(main, drawing);
                    current.Blocks.Add(new RawBlock
                    {
                        Kind = "figure",
                        Text = image.name,
                        Bounds = new Box { X = left, Y = cursorY, Width = Math.Min(contentWidth, image.width), Height = Math.Max(24, image.height) },
                        Confidence = 0.9,
                        Source = "native-word-image",
                        ImageBytes = image.bytes
                    });
                    cursorY += Math.Max(24, image.height) + 6;
                }
            }
            else if (element is Table table)
            {
                var block = ReadTable(table, left, cursorY, contentWidth);
                current.Blocks.Add(block);
                cursorY += block.Bounds.Height + 8;
            }

            if (cursorY > pageHeight - 48)
            {
                pages.Add(current);
                current = NewPage(pages.Count + 1);
                cursorY = 36;
            }
        }

        foreach (var chartPart in main.ChartParts)
        {
            var chart = ReadChart(chartPart);
            if (chart is not null)
            {
                current.Blocks.Add(chart);
            }
        }

        if (current.Blocks.Count > 0 || pages.Count == 0)
        {
            pages.Add(current);
        }

        foreach (var page in pages)
        {
            page.Width = pageWidth;
            page.Height = pageHeight;
            page.TextLayerReliable = page.Blocks.Any(b => b.Kind == "text" && b.Text.Length > 0);
            page.NeedsRecognition = false;
        }

        return new RawDocument { Format = "docx", Pages = pages };
    }

    private static RawPage NewPage(int number) => new() { Number = number, Width = 612, Height = 792 };

    private static RawBlock ReadTable(Table table, double x, double y, double width)
    {
        var rows = table.Elements<TableRow>().ToList();
        var cells = new List<RawCell>();
        var rowIndex = 0;
        var maxCols = 1;
        foreach (var row in rows)
        {
            var col = 0;
            foreach (var cell in row.Elements<TableCell>())
            {
                var span = cell.TableCellProperties?.GridSpan?.Val?.Value ?? 1;
                var vMerge = cell.TableCellProperties?.VerticalMerge;
                var rowSpan = 1;
                if (vMerge is not null && (vMerge.Val is null || vMerge.Val.Value == MergedCellValues.Restart))
                {
                    rowSpan = CountVerticalSpan(rows, rowIndex, col);
                }
                else if (vMerge is not null && vMerge.Val?.Value == MergedCellValues.Continue)
                {
                    col += span;
                    continue;
                }

                var text = string.Concat(cell.Descendants<Text>().Select(t => t.Text)).Trim();
                cells.Add(new RawCell
                {
                    Row = rowIndex,
                    Column = col,
                    RowSpan = rowSpan,
                    ColumnSpan = span,
                    Text = text,
                    Confidence = 1,
                    Bounds = new Box { X = x + col * (width / Math.Max(1, row.Elements<TableCell>().Count())), Y = y + rowIndex * 18, Width = width / Math.Max(1, row.Elements<TableCell>().Count()) * span, Height = 18 * rowSpan }
                });
                col += span;
            }
            maxCols = Math.Max(maxCols, col);
            rowIndex++;
        }

        var nested = table.Descendants<Table>().Skip(1).Any();
        return new RawBlock
        {
            Kind = "table",
            Text = string.Join("\n", cells.Select(c => c.Text)),
            Bounds = new Box { X = x, Y = y, Width = width, Height = Math.Max(18, rowIndex * 18) },
            Confidence = nested ? 0.85 : 0.98,
            Source = nested ? "native-word-nested-table" : "native-word-table",
            Cells = cells
        };
    }

    private static int CountVerticalSpan(List<TableRow> rows, int startRow, int column)
    {
        var span = 1;
        for (var r = startRow + 1; r < rows.Count; r++)
        {
            var cells = rows[r].Elements<TableCell>().ToList();
            if (column >= cells.Count)
            {
                break;
            }
            var merge = cells[column].TableCellProperties?.VerticalMerge;
            if (merge is null || merge.Val?.Value == MergedCellValues.Restart)
            {
                break;
            }
            span++;
        }
        return span;
    }

    private static (string name, double width, double height, byte[]? bytes) TryReadImage(MainDocumentPart main, DocumentFormat.OpenXml.Wordprocessing.Drawing drawing)
    {
        try
        {
            var blip = drawing.Descendants<DocumentFormat.OpenXml.Drawing.Blip>().FirstOrDefault();
            var extent = drawing.Descendants<DocumentFormat.OpenXml.Drawing.Wordprocessing.Extent>().FirstOrDefault();
            var width = extent?.Cx?.Value / 9525.0 ?? 120;
            var height = extent?.Cy?.Value / 9525.0 ?? 80;
            if (blip?.Embed?.Value is string id)
            {
                var part = (ImagePart)main.GetPartById(id);
                using var s = part.GetStream();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                return (part.Uri.ToString(), width, height, ms.ToArray());
            }
            return ("image", width, height, null);
        }
        catch
        {
            return ("image", 120, 80, null);
        }
    }

    private static RawBlock? ReadChart(ChartPart chartPart)
    {
        try
        {
            var chart = chartPart.ChartSpace?.Descendants<Chart>().FirstOrDefault();
            if (chart is null)
            {
                return null;
            }

            var type = chart.PlotArea?.ChildElements.FirstOrDefault()?.LocalName ?? "chart";
            var series = chart.Descendants<DocumentFormat.OpenXml.Drawing.Charts.SeriesText>()
                .Select(s => s.InnerText)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct()
                .ToList();
            var values = chart.Descendants<NumericValue>().Select(v => v.Text).Where(v => !string.IsNullOrWhiteSpace(v)).Take(24).ToList();
            return new RawBlock
            {
                Kind = "figure",
                Text = string.Join(", ", series.Concat(values)),
                Bounds = new Box { X = 54, Y = 36, Width = 400, Height = 220 },
                Confidence = series.Count > 0 || values.Count > 0 ? 0.9 : 0.4,
                Source = "native-word-chart",
                ChartType = type,
                ChartSeries = series.Concat(values).ToList()
            };
        }
        catch
        {
            return null;
        }
    }
}
