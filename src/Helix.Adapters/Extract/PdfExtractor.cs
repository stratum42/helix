using Tabula;
using Tabula.Extractors;
using UglyToad.PdfPig;
using UglyToad.PdfPig.AcroForms.Fields;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;

namespace Helix.Adapters.Extract;

public static class PdfExtractor
{
    public static RawDocument Extract(byte[] bytes)
    {
        using var document = PdfDocument.Open(bytes);
        var pages = new List<RawPage>();
        AcroFormFields(document, out var fieldsByPage);

        for (var number = 1; number <= document.NumberOfPages; number++)
        {
            var page = document.GetPage(number);
            var raw = new RawPage
            {
                Number = number,
                Width = page.Width,
                Height = page.Height
            };

            var lines = GroupWords(page);
            var textLength = lines.Sum(l => l.Text.Length);
            raw.TextLayerReliable = textLength >= 20;
            raw.NeedsRecognition = !raw.TextLayerReliable;

            foreach (var line in lines)
            {
                raw.Blocks.Add(new RawBlock
                {
                    Kind = "text",
                    Text = line.Text,
                    Bounds = line.Bounds,
                    Confidence = 0.95,
                    Source = "native-pdf"
                });
            }

            foreach (var table in ExtractTables(document, page, number))
            {
                raw.Blocks.Add(table);
            }

            if (fieldsByPage.TryGetValue(number, out var fields))
            {
                raw.Blocks.AddRange(fields);
            }

            foreach (var image in page.GetImages())
            {
                raw.Blocks.Add(new RawBlock
                {
                    Kind = "figure",
                    Text = "embedded-image",
                    Bounds = ToTopLeft(image.BoundingBox, page.Height),
                    Confidence = 0.8,
                    Source = "native-pdf-image"
                });
            }

            var chart = TryChart(page);
            if (chart is not null)
            {
                raw.Blocks.Add(chart);
            }

            pages.Add(raw);
        }

        return new RawDocument { Format = "pdf", Pages = pages };
    }

    private static void AcroFormFields(PdfDocument document, out Dictionary<int, List<RawBlock>> fieldsByPage)
    {
        fieldsByPage = [];
        if (!document.TryGetForm(out var form) || form is null)
        {
            return;
        }

        for (var page = 1; page <= document.NumberOfPages; page++)
        {
            var height = document.GetPage(page).Height;
            var blocks = new List<RawBlock>();
            foreach (var field in form.GetFieldsForPage(page))
            {
                var label = field.Information?.PartialName ?? field.Information?.MappingName ?? "field";
                var value = field switch
                {
                    AcroTextField text => text.Value ?? "",
                    AcroCheckboxField checkbox => checkbox.CurrentValue.Data ?? "",
                    AcroComboBoxField combo => string.Join(", ", combo.SelectedOptions),
                    AcroListBoxField list => string.Join(", ", list.SelectedOptions),
                    _ => ""
                };
                var bounds = field.Bounds is PdfRectangle rect ? ToTopLeft(rect, height) : new Box();
                blocks.Add(new RawBlock
                {
                    Kind = "text",
                    Text = string.IsNullOrWhiteSpace(value) ? label : $"{label}: {value}",
                    Bounds = bounds,
                    Confidence = 0.97,
                    Source = "native-pdf-acroform"
                });
            }
            if (blocks.Count > 0)
            {
                fieldsByPage[page] = blocks;
            }
        }
    }

    private static List<(string Text, Box Bounds)> GroupWords(Page page)
    {
        var words = page.GetWords().Where(w => !string.IsNullOrWhiteSpace(w.Text)).ToList();
        var lines = new List<(string Text, Box Bounds)>();
        if (words.Count == 0)
        {
            return lines;
        }

        var ordered = words
            .OrderByDescending(w => w.BoundingBox.Bottom)
            .ThenBy(w => w.BoundingBox.Left)
            .ToList();
        var current = new List<UglyToad.PdfPig.Content.Word> { ordered[0] };
        for (var i = 1; i < ordered.Count; i++)
        {
            var word = ordered[i];
            var prev = current[^1];
            var sameLine = Math.Abs(word.BoundingBox.Bottom - prev.BoundingBox.Bottom) <= Math.Max(2, prev.BoundingBox.Height * 0.6);
            if (sameLine)
            {
                current.Add(word);
            }
            else
            {
                lines.Add(ToWordLine(current, page.Height));
                current = [word];
            }
        }
        lines.Add(ToWordLine(current, page.Height));
        return lines;
    }

    private static (string Text, Box Bounds) ToWordLine(List<UglyToad.PdfPig.Content.Word> words, double pageHeight)
    {
        var ordered = words.OrderBy(w => w.BoundingBox.Left).ToList();
        var text = string.Join(" ", ordered.Select(w => w.Text));
        var left = ordered.Min(w => w.BoundingBox.Left);
        var right = ordered.Max(w => w.BoundingBox.Right);
        var bottom = ordered.Min(w => w.BoundingBox.Bottom);
        var top = ordered.Max(w => w.BoundingBox.Top);
        return (text, Box.FromEdges(left, pageHeight - top, right, pageHeight - bottom));
    }

    private static List<(string Text, Box Bounds)> GroupLines(Page page)
    {
        var letters = page.Letters.Where(l => !string.IsNullOrWhiteSpace(l.Value)).ToList();
        var lines = new List<(string Text, Box Bounds)>();
        if (letters.Count == 0)
        {
            return lines;
        }

        var ordered = letters
            .OrderByDescending(l => l.BoundingBox.Bottom)
            .ThenBy(l => l.BoundingBox.Left)
            .ToList();

        var current = new List<Letter> { ordered[0] };
        for (var i = 1; i < ordered.Count; i++)
        {
            var letter = ordered[i];
            var prev = current[^1];
            var sameLine = Math.Abs(letter.BoundingBox.Bottom - prev.BoundingBox.Bottom) <= Math.Max(2, prev.BoundingBox.Height * 0.6);
            if (sameLine)
            {
                current.Add(letter);
            }
            else
            {
                lines.Add(ToLine(current, page.Height));
                current = [letter];
            }
        }
        lines.Add(ToLine(current, page.Height));
        return lines;
    }

    private static (string Text, Box Bounds) ToLine(List<Letter> letters, double pageHeight)
    {
        var ordered = letters.OrderBy(l => l.BoundingBox.Left).ToList();
        var text = JoinLetters(ordered);
        var left = ordered.Min(l => l.BoundingBox.Left);
        var right = ordered.Max(l => l.BoundingBox.Right);
        var bottom = ordered.Min(l => l.BoundingBox.Bottom);
        var top = ordered.Max(l => l.BoundingBox.Top);
        return (text, Box.FromEdges(left, pageHeight - top, right, pageHeight - bottom));
    }

    private static string JoinLetters(List<Letter> ordered)
    {
        if (ordered.Count == 0)
        {
            return "";
        }

        var builder = new System.Text.StringBuilder();
        builder.Append(ordered[0].Value);
        for (var i = 1; i < ordered.Count; i++)
        {
            var gap = ordered[i].BoundingBox.Left - ordered[i - 1].BoundingBox.Right;
            var width = Math.Max(1.0, ordered[i - 1].BoundingBox.Width);
            if (gap > width * 0.35)
            {
                builder.Append(' ');
            }
            builder.Append(ordered[i].Value);
        }
        return builder.ToString();
    }

    private static List<RawBlock> ExtractTables(PdfDocument document, Page page, int number)
    {
        var tables = new List<RawBlock>();
        try
        {
            var area = ObjectExtractor.Extract(document, number);
            TryAddTables(tables, new SpreadsheetExtractionAlgorithm().Extract(area), page.Height, "native-pdf-table-lattice");
            if (tables.Count == 0)
            {
                TryAddTables(tables, new BasicExtractionAlgorithm().Extract(area), page.Height, "native-pdf-table-stream");
            }
        }
        catch
        {
            // Table extraction is best-effort; text extraction still proceeds.
        }
        return tables;
    }

    private static void TryAddTables(List<RawBlock> target, IReadOnlyList<Table> tables, double pageHeight, string source)
    {
        foreach (var table in tables)
        {
            var cells = new List<RawCell>();
            var rowIndex = 0;
            foreach (var row in table.Rows)
            {
                var col = 0;
                foreach (var cell in row)
                {
                    var text = cell.GetText()?.Trim() ?? "";
                    cells.Add(new RawCell
                    {
                        Row = rowIndex,
                        Column = col,
                        Text = text,
                        Confidence = string.IsNullOrWhiteSpace(text) ? 0.4 : 0.9,
                        Bounds = ToTopLeft(cell.BoundingBox, pageHeight)
                    });
                    col++;
                }
                rowIndex++;
            }

            var rowCount = cells.Select(c => c.Row).Distinct().Count();
            var colCount = cells.Select(c => c.Column).Distinct().Count();
            if (cells.Count == 0 || rowCount < 2 || colCount < 2)
            {
                continue;
            }

            var bounds = cells.Select(c => c.Bounds).Aggregate((a, b) => a.Union(b));
            target.Add(new RawBlock
            {
                Kind = "table",
                Text = string.Join("\n", cells.Select(c => c.Text)),
                Bounds = bounds,
                Confidence = 0.88,
                Source = source,
                Cells = cells
            });
        }
    }

    private static RawBlock? TryChart(Page page)
    {
        try
        {
            var paths = page.Paths;
            if (paths is null || paths.Count < 4)
            {
                return null;
            }

            var rects = paths.Count(p => p.IsFilled || p.IsStroked);
            if (rects < 4)
            {
                return null;
            }

            return new RawBlock
            {
                Kind = "figure",
                Text = "vector-chart",
                Bounds = new Box { X = 0, Y = 0, Width = page.Width, Height = page.Height },
                Confidence = 0.45,
                Source = "native-pdf-chart",
                ChartType = "unknown-vector",
                ChartSeries = []
            };
        }
        catch
        {
            return null;
        }
    }

    private static Box ToTopLeft(PdfRectangle rect, double pageHeight) =>
        Box.FromEdges(rect.Left, pageHeight - rect.Top, rect.Right, pageHeight - rect.Bottom);
}
