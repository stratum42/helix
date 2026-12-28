using System.Collections.Frozen;
using System.Globalization;
using Helix;
using Helix.Adapters.Contracts;
using Tabula;
using Tabula.Extractors;
using UglyToad.PdfPig;
using UglyToad.PdfPig.AcroForms.Fields;
using UglyToad.PdfPig.Annotations;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using PdfPage = UglyToad.PdfPig.Content.Page;

namespace Helix.Adapters.Sources;

internal sealed class PdfExtractor
{
    private static readonly FrozenDictionary<Type, Func<AcroFieldBase, FormFieldSnapshot>> FieldReaders =
        new Dictionary<Type, Func<AcroFieldBase, FormFieldSnapshot>>
        {
            [typeof(AcroTextField)] = field => ReadText((AcroTextField)field),
            [typeof(AcroCheckboxField)] = field => ReadCheckbox((AcroCheckboxField)field),
            [typeof(AcroRadioButtonField)] = field => ReadRadio((AcroRadioButtonField)field),
            [typeof(AcroRadioButtonsField)] = field => ReadRadioGroup((AcroRadioButtonsField)field),
            [typeof(AcroComboBoxField)] = field => ReadCombo((AcroComboBoxField)field),
            [typeof(AcroListBoxField)] = field => ReadList((AcroListBoxField)field),
            [typeof(AcroSignatureField)] = field => ReadSignature((AcroSignatureField)field),
            [typeof(AcroPushButtonField)] = field => ReadButton((AcroPushButtonField)field)
        }.ToFrozenDictionary();

    private static readonly FrozenSet<AnnotationType> SafeAnnotations = FrozenSet.ToFrozenSet(
    [
        AnnotationType.Text,
        AnnotationType.FreeText,
        AnnotationType.Highlight,
        AnnotationType.Underline,
        AnnotationType.Squiggly,
        AnnotationType.StrikeOut,
        AnnotationType.Stamp,
        AnnotationType.Caret,
        AnnotationType.Ink,
        AnnotationType.Popup,
        AnnotationType.Square,
        AnnotationType.Circle,
        AnnotationType.Line,
        AnnotationType.Polygon,
        AnnotationType.PolyLine,
        AnnotationType.Link
    ]);

    private readonly PdfDocument _document;
    private readonly HelixConfiguration _config;
    private readonly SecurityBudget _budget;
    private int _serial;

    public PdfExtractor(PdfDocument document, HelixConfiguration config, SecurityBudget budget)
    {
        _document = document;
        _config = config;
        _budget = budget;
    }

    public ExtractedPage Extract(int pageNumber, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var page = _document.GetPage(pageNumber);
        var extracted = new ExtractedPage
        {
            Number = pageNumber,
            Width = page.Width,
            Height = page.Height
        };

        var tables = ExtractTables(page, cancellationToken);
        var tableBounds = tables.Select(t => t.Bounds).ToArray();
        foreach (var table in tables)
            extracted.Blocks.Add(table);

        foreach (var paragraph in ReadParagraphs(page, tableBounds, cancellationToken))
            extracted.Blocks.Add(paragraph);

        var form = ReadForm(page);
        if (form is not null)
            extracted.Blocks.Add(form);

        foreach (var annotation in ReadAnnotations(page))
            extracted.Blocks.Add(annotation);

        var images = new List<BoundingBox>();
        foreach (var image in page.GetImages())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var block = ReadImage(page, image);
            extracted.Blocks.Add(block);
            images.Add(block.Bounds);
        }

        var chart = TryChart(page, tableBounds);
        if (chart is not null)
            extracted.Blocks.Add(chart);

        var diagram = TryDiagram(page, tableBounds);
        if (diagram is not null)
            extracted.Blocks.Add(diagram);

        Order(extracted);
        GroupLists(extracted);
        var textLength = extracted.Blocks.Where(b => b.Kind == "text" && b.Type != ElementType.Form && b.Type != ElementType.Annotation).Sum(b => b.Text.Length);
        extracted.Recognition = textLength < Math.Max(1, _config.MinimumNativeTextLength)
            ? RecognitionMode.Full
            : images.Count > 0 ? RecognitionMode.Regions : RecognitionMode.Native;
        extracted.Regions = extracted.Recognition == RecognitionMode.Regions ? images.ToArray() : [];
        return extracted;
    }

    private List<Block> ExtractTables(PdfPage page, CancellationToken cancellationToken)
    {
        var tables = new List<Block>();
        try
        {
            var area = ObjectExtractor.Extract(_document, page.Number);
            AddTables(tables, new SpreadsheetExtractionAlgorithm().Extract(area), page, "native-pdf-table-lattice");
            if (tables.Count == 0)
                AddTables(tables, new BasicExtractionAlgorithm().Extract(area), page, "native-pdf-table-stream");
        }
        catch (InvalidOperationException)
        {
            return tables;
        }
        catch (ArgumentException)
        {
            return tables;
        }
        catch (PdfDocumentFormatException)
        {
            return tables;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return tables;
    }

    private void AddTables(List<Block> target, IReadOnlyList<Table> tables, PdfPage page, string source)
    {
        foreach (var table in tables)
        {
            if (table.RowCount < 2 || table.ColumnCount < 2)
                continue;

            var cells = new List<TableCell>();
            for (var row = 0; row < table.RowCount; row++)
            {
                for (var column = 0; column < table.ColumnCount; column++)
                {
                    var cell = table[row, column];
                    if (cell.IsPlaceholder)
                        continue;
                    var text = cell.GetText()?.Trim() ?? "";
                    var cellBounds = ToTopLeft(cell.BoundingBox, page);
                    var content = string.IsNullOrWhiteSpace(text)
                        ? Array.Empty<Block>()
                        :
                        [
                            NativeBlocks.Create(
                                NextId(page.Number),
                                "",
                                ElementType.Paragraph,
                                text,
                                cellBounds,
                                NativeBlocks.Source(source),
                                0,
                                textContent: NativeBlocks.Text(0, [NativeBlocks.Line(text, cellBounds, [])]))
                        ];
                    cells.Add(new TableCell
                    {
                        Row = row,
                        Column = column,
                        RowSpan = 1,
                        ColumnSpan = cell.IsSpanning ? 1 : 1,
                        IsHeader = row == 0,
                        Text = text,
                        Confidence = string.IsNullOrWhiteSpace(text) ? 0.4 : 0.92,
                        Bounds = cellBounds,
                        Provenance = NativeBlocks.Source(source),
                        Content = content
                    });
                }
            }

            if (cells.Count == 0)
                continue;
            InferSpans(cells);
            var bounds = cells.Select(c => c.Bounds).Aggregate((a, b) => a.Union(b));
            target.Add(NativeBlocks.Create(
                NextId(page.Number),
                "",
                ElementType.Table,
                string.Join("\n", cells.Select(c => c.Text)),
                bounds,
                NativeBlocks.Source(source),
                0,
                cells: cells.ToArray(),
                confidence: 0.88));
        }
    }

    private static void InferSpans(List<TableCell> cells)
    {
        foreach (var cell in cells)
        {
            var rowSpan = 1;
            var columnSpan = 1;
            foreach (var other in cells)
            {
                if (other.Row == cell.Row && other.Column > cell.Column && NearlySame(other.Bounds.Y, cell.Bounds.Y) && other.Bounds.X < cell.Bounds.Right - 0.5)
                    columnSpan = Math.Max(columnSpan, other.Column - cell.Column);
            }
            cell.RowSpan = rowSpan;
            cell.ColumnSpan = Math.Max(1, columnSpan);
        }
    }

    private List<Block> ReadParagraphs(PdfPage page, BoundingBox[] tableBounds, CancellationToken cancellationToken)
    {
        var words = page.GetWords().Where(w => !string.IsNullOrWhiteSpace(w.Text)).ToList();
        var lines = GroupWordLines(words, page);
        var underlines = page.GetAnnotations()
            .Where(annotation => annotation.Type == AnnotationType.Underline)
            .Select(annotation => ToTopLeft(annotation.Rectangle, page))
            .ToArray();
        if (underlines.Length > 0)
        {
            lines = lines.Select(line => line with
            {
                Spans = line.Spans.Select(span =>
                {
                    if (!underlines.Any(box => NativeBlocks.Overlaps(span.Bounds, box)))
                        return span;
                    span.Formatting.Underline = true;
                    return span;
                }).ToArray()
            }).ToList();
        }
        var blocks = new List<Block>();
        if (lines.Count == 0)
            return blocks;

        var medianSize = Median(lines.Select(l => l.FontSize).Where(s => s > 0).DefaultIfEmpty(11));
        var paragraph = new List<TextLineModel>();
        foreach (var line in lines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (tableBounds.Any(table => NativeBlocks.ContainsCenter(table, line.Bounds)))
                continue;

            if (paragraph.Count > 0 && !SameParagraph(paragraph[^1], line))
            {
                blocks.Add(ToParagraph(paragraph, page.Number, medianSize));
                paragraph.Clear();
            }
            paragraph.Add(line);
        }

        if (paragraph.Count > 0)
            blocks.Add(ToParagraph(paragraph, page.Number, medianSize));
        return blocks;
    }

    private Block ToParagraph(List<TextLineModel> lines, int pageNumber, double medianSize)
    {
        var text = string.Join(" ", lines.Select(l => l.Text));
        var bounds = lines.Select(l => l.Bounds).Aggregate((a, b) => a.Union(b));
        var type = ClassifyLine(lines[0], medianSize);
        var math = lines.SelectMany(l => l.Spans).Any(span => Helix.Adapters.Language.FormulaScan.IsMathFont(span.Formatting.FontName));
        if (math && lines.SelectMany(l => l.Spans).All(span => Helix.Adapters.Language.FormulaScan.IsMathFont(span.Formatting.FontName) || string.IsNullOrWhiteSpace(span.Text)))
            type = ElementType.Formula;
        var level = type == ElementType.Heading ? HeadingLevel(lines[0].FontSize, medianSize) : 0;
        var helixLines = lines.Select(l => NativeBlocks.Line(l.Text, l.Bounds, l.Spans)).ToArray();
        var block = NativeBlocks.Create(
            NextId(pageNumber),
            "",
            type,
            text,
            bounds,
            NativeBlocks.Source("native-pdf"),
            0,
            textContent: NativeBlocks.Text(level, helixLines),
            confidence: 0.96);
        if (type == ElementType.Formula)
        {
            block.Formula = new FormulaContent
            {
                Text = text,
                Linear = text,
                Bounds = bounds,
                Displayed = true
            };
        }
        return block;
    }

    private static ElementType ClassifyLine(TextLineModel line, double medianSize)
    {
        var trimmed = line.Text.TrimStart();
        if (IsListItem(trimmed))
            return ElementType.ListItem;
        if (line.FontSize >= medianSize * 1.28 && trimmed.Length <= 120)
            return ElementType.Heading;
        return ElementType.Paragraph;
    }

    private static int HeadingLevel(double size, double median)
    {
        if (size >= median * 1.8) return 1;
        if (size >= median * 1.5) return 2;
        return 3;
    }

    private static bool IsListItem(string text) => Helix.Adapters.Language.ListMarkers.IsListItem(text);

    private static bool SameParagraph(TextLineModel previous, TextLineModel next)
    {
        var gap = next.Bounds.Y - previous.Bounds.Bottom;
        var limit = Math.Max(previous.Bounds.Height, next.Bounds.Height) * 0.85;
        return gap <= limit && Math.Abs(previous.Bounds.X - next.Bounds.X) < 36 && Math.Abs(previous.FontSize - next.FontSize) < 1.2;
    }

    private List<TextLineModel> GroupWordLines(List<Word> words, PdfPage page)
    {
        var lines = new List<TextLineModel>();
        if (words.Count == 0)
            return lines;

        var ordered = words
            .OrderByDescending(w => w.BoundingBox.Bottom)
            .ThenBy(w => w.BoundingBox.Left)
            .ToList();
        var current = new List<Word> { ordered[0] };
        for (var i = 1; i < ordered.Count; i++)
        {
            var word = ordered[i];
            var previous = current[^1];
            var sameLine = Math.Abs(word.BoundingBox.Bottom - previous.BoundingBox.Bottom) <= Math.Max(2, previous.BoundingBox.Height * 0.6);
            if (sameLine)
            {
                current.Add(word);
            }
            else
            {
                lines.Add(ToWordLine(current, page));
                current = [word];
            }
        }
        lines.Add(ToWordLine(current, page));
        return lines;
    }

    private TextLineModel ToWordLine(List<Word> words, PdfPage page)
    {
        var ordered = words.OrderBy(w => w.BoundingBox.Left).ToList();
        var spans = new List<TextSpan>();
        var text = string.Join(" ", ordered.Select(w => w.Text));
        foreach (var word in ordered)
        {
            var letters = word.Letters;
            var first = letters.Count > 0 ? letters[0] : null;
            var bounds = ToTopLeft(word.BoundingBox, page);
            spans.Add(NativeBlocks.Span(
                word.Text,
                bounds,
                NativeBlocks.Source("native-pdf"),
                NativeBlocks.Format(
                    first?.FontDetails?.IsBold == true,
                    first?.FontDetails?.IsItalic == true,
                    false,
                    word.FontName,
                    first is null ? 0 : first.PointSize > 0 ? first.PointSize : first.FontSize)));
        }

        var lineBounds = ordered.Select(w => ToTopLeft(w.BoundingBox, page)).Aggregate((a, b) => a.Union(b));
        var fontSize = ordered.SelectMany(w => w.Letters).DefaultIfEmpty().Average(l => l is null ? 11 : l.PointSize > 0 ? l.PointSize : l.FontSize);
        return new TextLineModel(text, lineBounds, spans.ToArray(), fontSize);
    }

    private Block? ReadForm(PdfPage page)
    {
        if (!_document.TryGetForm(out var form) || form is null)
            return null;

        var fields = new List<FormField>();
        foreach (var field in form.GetFieldsForPage(page.Number))
        {
            var snapshot = ReadField(field);
            var bounds = field.Bounds is PdfRectangle rect ? ToTopLeft(rect, page) : BoundingBox.Empty;
            fields.Add(new FormField
            {
                Id = NextId(page.Number),
                Name = snapshot.Name,
                Label = snapshot.Label,
                FieldType = snapshot.Type,
                Value = snapshot.Value,
                Options = snapshot.Options,
                Selected = snapshot.Selected.HasValue ? new Nullable<bool>(snapshot.Selected.Value) : new Nullable<bool>(),
                IsEmpty = snapshot.IsEmpty,
                Bounds = bounds,
                LabelBounds = bounds,
                Confidence = 0.97,
                Provenance = NativeBlocks.Source("native-pdf-acroform")
            });
        }

        if (fields.Count == 0)
            return null;

        var union = fields.Select(f => f.Bounds).Where(b => b.Area > 0).DefaultIfEmpty(BoundingBox.Empty).Aggregate((a, b) => a.Union(b));
        return NativeBlocks.Create(
            NextId(page.Number),
            "",
            ElementType.Form,
            string.Join("\n", fields.Select(f => string.IsNullOrWhiteSpace(f.Value) ? f.Label : $"{f.Label}: {f.Value}")),
            union,
            NativeBlocks.Source("native-pdf-acroform"),
            0,
            form: new FormContent { Name = "AcroForm", Fields = fields.ToArray() });
    }

    private static FormFieldSnapshot ReadField(AcroFieldBase field)
    {
        if (FieldReaders.TryGetValue(field.GetType(), out var reader))
            return reader(field);
        var name = FieldName(field);
        return new FormFieldSnapshot(name, name, FormFieldType.Text, "", [], null, true);
    }

    private static FormFieldSnapshot ReadText(AcroTextField field)
    {
        var name = FieldName(field);
        var value = field.Value ?? "";
        return new FormFieldSnapshot(name, field.Information?.AlternateName ?? name, FormFieldType.Text, value, [], null, string.IsNullOrWhiteSpace(value));
    }

    private static FormFieldSnapshot ReadCheckbox(AcroCheckboxField field)
    {
        var name = FieldName(field);
        return new FormFieldSnapshot(name, field.Information?.AlternateName ?? name, FormFieldType.Checkbox, field.CurrentValue.Data ?? "", [], field.IsChecked, !field.IsChecked);
    }

    private static FormFieldSnapshot ReadRadio(AcroRadioButtonField field)
    {
        var name = FieldName(field);
        return new FormFieldSnapshot(name, field.Information?.AlternateName ?? name, FormFieldType.Radio, field.CurrentValue.Data ?? "", [], field.IsSelected, !field.IsSelected);
    }

    private static FormFieldSnapshot ReadRadioGroup(AcroRadioButtonsField field)
    {
        var name = FieldName(field);
        var radios = field.Children.OfType<AcroRadioButtonField>().ToList();
        var options = radios.Select(child => child.CurrentValue.Data ?? "").Where(v => v.Length > 0).ToArray();
        var selectedChild = radios.FirstOrDefault(child => child.IsSelected);
        var selected = selectedChild is not null;
        var value = selectedChild?.CurrentValue.Data ?? "";
        return new FormFieldSnapshot(name, field.Information?.AlternateName ?? name, FormFieldType.Radio, value, options, selected, !selected);
    }

    private static FormFieldSnapshot ReadCombo(AcroComboBoxField field)
    {
        var name = FieldName(field);
        var value = string.Join(", ", field.SelectedOptions);
        return new FormFieldSnapshot(name, field.Information?.AlternateName ?? name, FormFieldType.Choice, value, field.Options.Select(o => o.Name).ToArray(), field.SelectedOptions.Count > 0, field.SelectedOptions.Count == 0);
    }

    private static FormFieldSnapshot ReadList(AcroListBoxField field)
    {
        var name = FieldName(field);
        var value = string.Join(", ", field.SelectedOptions);
        return new FormFieldSnapshot(name, field.Information?.AlternateName ?? name, FormFieldType.Choice, value, field.Options.Select(o => o.Name).ToArray(), field.SelectedOptions.Count > 0, field.SelectedOptions.Count == 0);
    }

    private static FormFieldSnapshot ReadSignature(AcroSignatureField field)
    {
        var name = FieldName(field);
        return new FormFieldSnapshot(name, field.Information?.AlternateName ?? name, FormFieldType.Signature, "", [], null, true);
    }

    private static FormFieldSnapshot ReadButton(AcroPushButtonField field)
    {
        var name = FieldName(field);
        return new FormFieldSnapshot(name, field.Information?.AlternateName ?? name, FormFieldType.Button, name, [], null, false);
    }

    private static string FieldName(AcroFieldBase field)
        => field.Information?.PartialName ?? field.Information?.MappingName ?? field.Information?.AlternateName ?? "field";

    private IEnumerable<Block> ReadAnnotations(PdfPage page)
    {
        foreach (var annotation in page.GetAnnotations())
        {
            if (!SafeAnnotations.Contains(annotation.Type))
                continue;
            var text = annotation.Content ?? annotation.Name ?? annotation.Type.ToString();
            if (string.IsNullOrWhiteSpace(text))
                continue;
            var bounds = ToTopLeft(annotation.Rectangle, page);
            yield return NativeBlocks.Create(
                NextId(page.Number),
                "",
                ElementType.Annotation,
                text,
                bounds,
                NativeBlocks.Source("native-pdf-annotation"),
                0,
                textContent: NativeBlocks.Text(0, [NativeBlocks.Line(text, bounds, [])]),
                confidence: 0.9);
        }
    }

    private Block ReadImage(PdfPage page, IPdfImage image)
    {
        var bounds = ToTopLeft(image.BoundingBox, page);
        ImageContent? content = null;
        byte[]? encoded = null;
        var mediaType = "application/octet-stream";
        if (image.TryGetPng(out var png) && png is { Length: > 0 })
        {
            encoded = png;
            mediaType = "image/png";
        }
        else if (image.TryGetBytesAsMemory(out var raw) && raw.Length > 0)
        {
            encoded = raw.ToArray();
            mediaType = ImageHeaders.Read(encoded, null).MediaType;
        }

        if (encoded is { Length: > 0 })
        {
            var info = ImageHeaders.Read(encoded, mediaType);
            var width = info.Width > 0 ? info.Width : image.WidthInSamples;
            var height = info.Height > 0 ? info.Height : image.HeightInSamples;
            if (width > 0 && height > 0)
                _budget.CheckImage(width, height);
            content = new ImageContent
            {
                Data = info.Data,
                MediaType = info.MediaType,
                Width = width,
                Height = height,
                AlternativeText = ""
            };
        }

        return NativeBlocks.Create(
            NextId(page.Number),
            "",
            ElementType.Picture,
            "embedded-image",
            bounds,
            NativeBlocks.Source("native-pdf-image"),
            0,
            image: content,
            confidence: 0.85);
    }

    private Block? TryChart(PdfPage page, BoundingBox[] tableBounds)
    {
        var bars = page.Paths
            .Where(p => p.IsFilled)
            .Select(p => p.GetBoundingRectangle())
            .Where(r => r.HasValue)
            .Select(r => ToTopLeft(r!.Value, page))
            .Where(b => b.Width >= 4 && b.Height >= 8 && b.Width < page.Width * 0.4)
            .Where(b => tableBounds.All(t => !NativeBlocks.ContainsCenter(t, b)))
            .OrderBy(b => b.X)
            .ToList();
        if (bars.Count < 3)
            return null;

        var aligned = bars.Where(b => Math.Abs(b.Bottom - bars[0].Bottom) < 6).ToList();
        if (aligned.Count < 3)
            return null;

        var maxHeight = aligned.Max(b => b.Height);
        var points = aligned.Select((bar, index) => new ChartPoint
        {
            Category = (index + 1).ToString(CultureInfo.InvariantCulture),
            X = new Nullable<double>(index + 1),
            Y = new Nullable<double>(bar.Height / Math.Max(1, maxHeight)),
            Label = "",
            ValueKind = ChartValueKind.Estimated,
            Confidence = 0.45,
            Bounds = bar,
            Provenance = NativeBlocks.Source("native-pdf-chart")
        }).ToArray();

        var bounds = aligned.Aggregate((a, b) => a.Union(b));
        return NativeBlocks.Create(
            NextId(page.Number),
            "",
            ElementType.Chart,
            "bar-chart",
            bounds,
            NativeBlocks.Source("native-pdf-chart"),
            0,
            chart: new ChartInfo
            {
                ChartType = "bar",
                Title = "",
                XAxis = new ChartAxis { Title = "", Unit = "", Minimum = new Nullable<double>(), Maximum = new Nullable<double>() },
                YAxis = new ChartAxis { Title = "", Unit = "", Minimum = new Nullable<double>(0), Maximum = new Nullable<double>(1) },
                Legend = [],
                Series = [new ChartSeries { Name = "series-1", Points = points }]
            },
            confidence: 0.45);
    }

    private Block? TryDiagram(PdfPage page, BoundingBox[] tableBounds)
    {
        var boxes = page.Paths
            .Where(p => p.IsStroked && !p.IsFilled)
            .Select(p => p.GetBoundingRectangle())
            .Where(r => r.HasValue)
            .Select(r => ToTopLeft(r!.Value, page))
            .Where(b => b.Width >= 24 && b.Height >= 16 && b.Width < page.Width * 0.6)
            .Where(b => tableBounds.All(t => !NativeBlocks.ContainsCenter(t, b)))
            .Take(24)
            .ToList();
        if (boxes.Count < 3)
            return null;

        var nodes = boxes.Select((box, index) => new DiagramNode
        {
            Id = $"n{index + 1}",
            Label = "",
            Bounds = box,
            Confidence = 0.4,
            Provenance = NativeBlocks.Source("native-pdf-diagram")
        }).ToArray();

        return NativeBlocks.Create(
            NextId(page.Number),
            "",
            ElementType.Diagram,
            "diagram",
            boxes.Aggregate((a, b) => a.Union(b)),
            NativeBlocks.Source("native-pdf-diagram"),
            0,
            diagram: new DiagramContent { Nodes = nodes, Edges = [] },
            confidence: 0.4);
    }

    private static void GroupLists(ExtractedPage page)
    {
        var grouped = new List<Block>();
        var index = 0;
        while (index < page.Blocks.Count)
        {
            if (page.Blocks[index].Type != ElementType.ListItem)
            {
                grouped.Add(page.Blocks[index]);
                index++;
                continue;
            }

            var items = new List<Block>();
            while (index < page.Blocks.Count && page.Blocks[index].Type == ElementType.ListItem)
            {
                items.Add(page.Blocks[index]);
                index++;
            }

            var ordered = Helix.Adapters.Language.ListMarkers.IsOrdered(items[0].Text);
            var bounds = items.Select(item => item.Bounds).Aggregate((left, right) => left.Union(right));
            grouped.Add(NativeBlocks.Create(
                "",
                "",
                ordered ? ElementType.OrderedList : ElementType.UnorderedList,
                string.Join("\n", items.Select(item => item.Text)),
                bounds,
                NativeBlocks.Source("native-pdf"),
                0,
                children: items.ToArray()));
        }

        page.Blocks.Clear();
        page.Blocks.AddRange(grouped);
    }

    private void Order(ExtractedPage page)
    {
        var ordered = page.Blocks
            .OrderBy(b => Column(b, page.Width))
            .ThenBy(b => b.Bounds.Y)
            .ThenBy(b => b.Bounds.X)
            .ToList();
        page.Blocks.Clear();
        var order = 1;
        foreach (var block in ordered)
        {
            block.ReadingOrder = order++;
            page.Blocks.Add(block);
        }
    }

    private static int Column(Block block, double pageWidth)
    {
        var center = block.Bounds.X + block.Bounds.Width / 2;
        return center < pageWidth * 0.48 ? 0 : center > pageWidth * 0.52 ? 1 : 0;
    }

    internal static BoundingBox ToTopLeft(PdfRectangle rect, PdfPage page)
    {
        var box = page.CropBox.Bounds;
        var rotation = page.Rotation.Value;
        return rotation switch
        {
            90 => NativeBlocks.Box(rect.Bottom - box.Bottom, rect.Left - box.Left, rect.Height, rect.Width),
            180 => NativeBlocks.Box(box.Right - rect.Right, rect.Bottom - box.Bottom, rect.Width, rect.Height),
            270 => NativeBlocks.Box(box.Top - rect.Top, box.Right - rect.Right, rect.Height, rect.Width),
            _ => NativeBlocks.Box(rect.Left - box.Left, box.Top - rect.Top, rect.Width, rect.Height)
        };
    }

    private static double Median(IEnumerable<double> values)
    {
        var ordered = values.OrderBy(v => v).ToArray();
        if (ordered.Length == 0)
            return 11;
        return ordered[ordered.Length / 2];
    }

    private static bool NearlySame(double a, double b) => Math.Abs(a - b) < 1.0;

    private string NextId(int page) => $"p{page}-{++_serial}";

    private bool IncludeImages() => !_config.IncludeFigureImages.HasValue || _config.IncludeFigureImages.Value;

    private readonly record struct TextLineModel(string Text, BoundingBox Bounds, TextSpan[] Spans, double FontSize);

    private readonly record struct FormFieldSnapshot(
        string Name,
        string Label,
        FormFieldType Type,
        string Value,
        string[] Options,
        bool? Selected,
        bool IsEmpty);
}
