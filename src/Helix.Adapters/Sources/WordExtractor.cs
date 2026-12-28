using System.Collections.Frozen;
using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Drawing.Charts;
using DocumentFormat.OpenXml.Drawing.Diagrams;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Helix;
using Helix.Adapters.Contracts;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;

namespace Helix.Adapters.Sources;

internal sealed class WordExtractor
{
    private static readonly FrozenDictionary<string, ElementType> StyleKinds = FrozenDictionary.ToFrozenDictionary(
        new Dictionary<string, ElementType>(StringComparer.OrdinalIgnoreCase)
        {
            ["Title"] = ElementType.Heading,
            ["Subtitle"] = ElementType.Heading,
            ["Heading1"] = ElementType.Heading,
            ["Heading2"] = ElementType.Heading,
            ["Heading3"] = ElementType.Heading,
            ["Heading4"] = ElementType.Heading,
            ["Heading5"] = ElementType.Heading,
            ["Heading6"] = ElementType.Heading,
            ["Heading7"] = ElementType.Heading,
            ["Heading8"] = ElementType.Heading,
            ["Heading9"] = ElementType.Heading,
            ["Caption"] = ElementType.Caption,
            ["Quote"] = ElementType.Paragraph,
            ["IntenseQuote"] = ElementType.Paragraph
        });

    private static readonly FrozenDictionary<string, int> HeadingLevels = FrozenDictionary.ToFrozenDictionary(
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["Title"] = 1,
            ["Subtitle"] = 2,
            ["Heading1"] = 1,
            ["Heading2"] = 2,
            ["Heading3"] = 3,
            ["Heading4"] = 4,
            ["Heading5"] = 5,
            ["Heading6"] = 6,
            ["Heading7"] = 7,
            ["Heading8"] = 8,
            ["Heading9"] = 9
        });

    private readonly MainDocumentPart _main;
    private readonly HelixConfiguration _config;
    private readonly SecurityBudget _budget;
    private readonly Provenance _provenance = NativeBlocks.Source("native-word");
    private readonly Dictionary<int, NumberLevel[]> _numbering = [];
    private readonly Dictionary<(int Id, int Level), int> _counters = [];
    private int _blockSerial;

    private sealed record NumberLevel(string Format, int Start, string Bullet);

    public WordExtractor(WordprocessingDocument document, HelixConfiguration config, SecurityBudget budget)
    {
        _main = document.MainDocumentPart ?? throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Word package has no main document part.");
        _config = config;
        _budget = budget;
        LoadNumbering();
    }

    public IReadOnlyList<ExtractedPage> Extract(CancellationToken cancellationToken)
    {
        var body = _main.Document?.Body ?? throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Word body is missing.");
        var layout = ReadLayout(body);
        var pages = new List<ExtractedPage>();
        var current = NewPage(1, layout);
        var cursor = new Cursor { Y = layout.Top };
        var pendingList = new List<Block>();
        ElementType? pendingListType = null;

        void FlushList()
        {
            if (pendingList.Count == 0 || pendingListType is null)
                return;
            var bounds = Union(pendingList.Select(b => b.Bounds));
            var text = string.Join("\n", pendingList.Select(b => b.Text));
            var list = NativeBlocks.Create(
                NextId(current.Number),
                "",
                pendingListType.Value,
                text,
                bounds,
                _provenance,
                current.Blocks.Count + 1,
                children: pendingList.ToArray(),
                textContent: NativeBlocks.Text(0, pendingList.SelectMany(LinesOf).ToArray()));
            foreach (var item in pendingList)
                item.ParentId = list.Id;
            current.Blocks.Add(list);
            pendingList.Clear();
            pendingListType = null;
        }

        void EnsureSpace(double height)
        {
            if (cursor.Y + height <= layout.Height - layout.Bottom)
                return;
            FlushList();
            FinishPage(current, layout);
            pages.Add(current);
            current = NewPage(pages.Count + 1, layout);
            cursor.Y = layout.Top;
        }

        foreach (var element in body.ChildElements)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (element)
            {
                case Paragraph paragraph:
                    if (HasPageBreak(paragraph) && current.Blocks.Count > 0)
                    {
                        FlushList();
                        FinishPage(current, layout);
                        pages.Add(current);
                        current = NewPage(pages.Count + 1, layout);
                        cursor.Y = layout.Top;
                    }

                    foreach (var block in ReadParagraph(paragraph, layout, current.Number, cursor, cancellationToken))
                    {
                        if (block.Type == ElementType.ListItem)
                        {
                            var listType = IsOrdered(paragraph) ? ElementType.OrderedList : ElementType.UnorderedList;
                            if (pendingListType is not null && pendingListType != listType)
                                FlushList();
                            pendingListType = listType;
                            pendingList.Add(block);
                            continue;
                        }

                        FlushList();
                        EnsureSpace(block.Bounds.Height);
                        current.Blocks.Add(block);
                    }
                    break;

                case Table table:
                    FlushList();
                    var tableBlock = ReadTable(table, layout, current.Number, layout.Left, cursor.Y, layout.ContentWidth, cancellationToken);
                    EnsureSpace(tableBlock.Bounds.Height);
                    tableBlock.Bounds = NativeBlocks.Box(layout.Left, cursor.Y, layout.ContentWidth, tableBlock.Bounds.Height);
                    current.Blocks.Add(tableBlock);
                    cursor.Y += tableBlock.Bounds.Height + 8;
                    break;

                case SdtBlock control:
                    FlushList();
                    foreach (var block in ReadContentControl(control, layout, current.Number, cursor, cancellationToken))
                    {
                        EnsureSpace(block.Bounds.Height);
                        current.Blocks.Add(block);
                    }
                    break;
            }
        }

        FlushList();
        FinishPage(current, layout);
        pages.Add(current);
        _budget.CheckPages(pages.Count);
        AssignOrder(pages);
        return pages;
    }

    private IEnumerable<Block> ReadParagraph(
        Paragraph paragraph,
        PageLayout layout,
        int pageNumber,
        Cursor cursor,
        CancellationToken cancellationToken)
    {
        var runs = ReadRuns(paragraph);
        var text = string.Concat(runs.Select(r => r.Text)).Trim();
        var style = paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value ?? "";
        var kind = ClassifyParagraph(paragraph, style);
        var level = HeadingLevel(paragraph, style);
        var indent = ReadIndent(paragraph);
        if (kind == ElementType.ListItem)
            text = WithListLabel(paragraph, text);
        var displayed = kind != ElementType.ListItem && runs.Count > 0 && runs.All(r => r.Formula) && runs.Any(r => r.Displayed || r.Formula);
        if (displayed)
            kind = ElementType.Formula;
        var height = Math.Max(14, runs.Count == 0 ? 16 : runs.Max(r => r.Formatting.FontSize > 0 ? r.Formatting.FontSize + 4 : 16));
        var left = layout.Left + Math.Max(0, indent.Points);
        var bounds = NativeBlocks.Box(left, cursor.Y, Math.Max(12, layout.ContentWidth - Math.Max(0, indent.Points)), height);

        if (!string.IsNullOrWhiteSpace(text) || kind == ElementType.ListItem)
        {
            var spans = PlaceSpans(runs, bounds);
            var line = NativeBlocks.Line(text, bounds, spans);
            var block = NativeBlocks.Create(
                NextId(pageNumber),
                "",
                kind,
                text,
                bounds,
                _provenance,
                0,
                textContent: NativeBlocks.Text(level, [line]));
            block.TextContent.IndentLevel = indent.Level;
            if (kind == ElementType.Formula)
            {
                block.Formula = new FormulaContent
                {
                    Text = text,
                    Linear = text,
                    Bounds = bounds,
                    Displayed = true
                };
            }
            yield return block;
            cursor.Y += height + 4;
        }

        foreach (var drawing in paragraph.Descendants<Drawing>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var figure = ReadDrawing(drawing, layout, pageNumber, cursor.Y);
            if (figure is null)
                continue;
            yield return figure;
            cursor.Y += figure.Bounds.Height + 6;
        }
    }

    private IEnumerable<Block> ReadContentControl(
        SdtBlock control,
        PageLayout layout,
        int pageNumber,
        Cursor cursor,
        CancellationToken cancellationToken)
    {
        var field = ReadControlField(control, layout, cursor.Y);
        var content = control.SdtContentBlock;
        var children = new List<Block>();
        if (content is not null)
        {
            foreach (var child in content.ChildElements)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (child is Paragraph paragraph)
                {
                    foreach (var block in ReadParagraph(paragraph, layout, pageNumber, cursor, cancellationToken))
                        children.Add(block);
                }
                else if (child is Table table)
                {
                    var tableBlock = ReadTable(table, layout, pageNumber, layout.Left, cursor.Y, layout.ContentWidth, cancellationToken);
                    children.Add(tableBlock);
                    cursor.Y += tableBlock.Bounds.Height + 8;
                }
            }
        }

        var bounds = children.Count > 0 ? Union(children.Select(c => c.Bounds)) : field.Bounds;
        var form = new FormContent
        {
            Name = field.Name,
            Fields = [field]
        };
        var formBlock = NativeBlocks.Create(
            NextId(pageNumber),
            "",
            ElementType.Form,
            string.IsNullOrWhiteSpace(field.Value) ? field.Label : $"{field.Label}: {field.Value}",
            bounds,
            NativeBlocks.Source("native-word-form"),
            0,
            form: form,
            children: children.ToArray());
        foreach (var child in children)
            child.ParentId = formBlock.Id;
        yield return formBlock;
    }

    private Block ReadTable(
        Table table,
        PageLayout layout,
        int pageNumber,
        double x,
        double y,
        double width,
        CancellationToken cancellationToken)
    {
        var rows = table.Elements<TableRow>().ToList();
        var cells = new List<TableCell>();
        var grid = EstimateColumns(rows);
        var colWidth = width / Math.Max(1, grid);
        var rowHeight = 18.0;
        var rowIndex = 0;

        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var header = row.TableRowProperties?.GetFirstChild<TableHeader>() is not null || rowIndex == 0 && LooksLikeHeader(row);
            var column = 0;
            foreach (var cell in row.Elements<DocumentFormat.OpenXml.Wordprocessing.TableCell>())
            {
                var span = Math.Max(1, cell.TableCellProperties?.GridSpan?.Val?.Value ?? 1);
                var merge = cell.TableCellProperties?.VerticalMerge;
                if (merge is not null && merge.Val?.Value == MergedCellValues.Continue)
                {
                    column += span;
                    continue;
                }

                var rowSpan = 1;
                if (merge is not null && (merge.Val is null || merge.Val.Value == MergedCellValues.Restart))
                    rowSpan = CountVerticalSpan(rows, rowIndex, column);

                var content = ReadCellContent(cell, layout, pageNumber, x + column * colWidth, y + rowIndex * rowHeight, colWidth * span, cancellationToken);
                var text = string.Join("\n", content.Select(b => b.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
                cells.Add(new TableCell
                {
                    Row = rowIndex,
                    Column = column,
                    RowSpan = rowSpan,
                    ColumnSpan = span,
                    IsHeader = header,
                    Text = text,
                    Confidence = 1,
                    Bounds = NativeBlocks.Box(x + column * colWidth, y + rowIndex * rowHeight, colWidth * span, rowHeight * rowSpan),
                    Provenance = NativeBlocks.Source("native-word-table"),
                    Content = content
                });
                column += span;
            }
            rowIndex++;
        }

        var height = Math.Max(rowHeight, rowIndex * rowHeight);
        var bounds = NativeBlocks.Box(x, y, width, height);
        return NativeBlocks.Create(
            NextId(pageNumber),
            "",
            ElementType.Table,
            string.Join("\n", cells.Select(c => c.Text)),
            bounds,
            NativeBlocks.Source("native-word-table"),
            0,
            cells: cells.ToArray());
    }

    private Block[] ReadCellContent(
        DocumentFormat.OpenXml.Wordprocessing.TableCell cell,
        PageLayout layout,
        int pageNumber,
        double x,
        double y,
        double width,
        CancellationToken cancellationToken)
    {
        var blocks = new List<Block>();
        var cursor = y + 2;
        foreach (var child in cell.ChildElements)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (child is Paragraph paragraph)
            {
                var localLayout = layout with { Left = x + 2, ContentWidth = Math.Max(12, width - 4) };
                var cellCursor = new Cursor { Y = cursor };
                foreach (var block in ReadParagraph(paragraph, localLayout, pageNumber, cellCursor, cancellationToken))
                    blocks.Add(block);
                cursor = cellCursor.Y;
            }
            else if (child is Table nested)
            {
                var table = ReadTable(nested, layout, pageNumber, x + 2, cursor, Math.Max(12, width - 4), cancellationToken);
                blocks.Add(table);
                cursor += table.Bounds.Height + 4;
            }
            else if (child is SdtBlock control)
            {
                var controlCursor = new Cursor { Y = cursor };
                foreach (var block in ReadContentControl(control, layout, pageNumber, controlCursor, cancellationToken))
                    blocks.Add(block);
                cursor = controlCursor.Y;
            }
        }
        return blocks.ToArray();
    }

    private Block? ReadDrawing(Drawing drawing, PageLayout layout, int pageNumber, double cursorY)
    {
        var extent = drawing.Descendants<DW.Extent>().FirstOrDefault();
        var width = extent?.Cx?.Value / 12700.0 ?? 120;
        var height = extent?.Cy?.Value / 12700.0 ?? 80;
        width = Math.Min(layout.ContentWidth, Math.Max(24, width));
        height = Math.Max(24, height);
        var bounds = NativeBlocks.Box(layout.Left, cursorY, width, height);
        var alt = drawing.Descendants<DW.DocProperties>().FirstOrDefault()?.Description?.Value
            ?? drawing.Descendants<DW.DocProperties>().FirstOrDefault()?.Name?.Value
            ?? "";

        var chartRef = drawing.Descendants<ChartReference>().FirstOrDefault();
        if (chartRef?.Id?.Value is string chartId)
            return ReadChart(chartId, bounds, pageNumber, alt);

        var diagram = drawing.Descendants<A.GraphicData>().FirstOrDefault(g => g.Uri?.Value?.Contains("diagram", StringComparison.OrdinalIgnoreCase) == true);
        if (diagram is not null)
            return ReadDiagram(drawing, bounds, pageNumber, alt);

        var blip = drawing.Descendants<A.Blip>().FirstOrDefault();
        if (blip?.Embed?.Value is string imageId)
            return ReadImage(imageId, bounds, pageNumber, alt);

        return NativeBlocks.Create(
            NextId(pageNumber),
            "",
            ElementType.Picture,
            string.IsNullOrWhiteSpace(alt) ? "drawing" : alt,
            bounds,
            NativeBlocks.Source("native-word-image"),
            0,
            confidence: 0.7);
    }

    private Block ReadImage(string relationshipId, BoundingBox bounds, int pageNumber, string alt)
    {
        byte[]? bytes = null;
        string mediaType = "application/octet-stream";
        try
        {
            var part = (ImagePart)_main.GetPartById(relationshipId);
            mediaType = part.ContentType;
            using var stream = part.GetStream();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            bytes = buffer.ToArray();
        }
        catch (ArgumentOutOfRangeException)
        {
            bytes = null;
        }
        catch (InvalidOperationException)
        {
            bytes = null;
        }
        catch (KeyNotFoundException)
        {
            bytes = null;
        }

        ImageContent? image = null;
        if (bytes is { Length: > 0 })
        {
            var info = ImageHeaders.Read(bytes, mediaType);
            if (info.Width > 0 && info.Height > 0)
                _budget.CheckImage(info.Width, info.Height);
            image = new ImageContent
            {
                Data = info.Data,
                MediaType = info.MediaType,
                Width = info.Width,
                Height = info.Height,
                AlternativeText = alt
            };
        }

        return NativeBlocks.Create(
            NextId(pageNumber),
            "",
            ElementType.Picture,
            string.IsNullOrWhiteSpace(alt) ? "embedded-image" : alt,
            bounds,
            NativeBlocks.Source("native-word-image"),
            0,
            image: image,
            confidence: 0.95);
    }

    private Block? ReadChart(string relationshipId, BoundingBox bounds, int pageNumber, string alt)
    {
        ChartPart part;
        try
        {
            part = (ChartPart)_main.GetPartById(relationshipId);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        var chart = part.ChartSpace?.GetFirstChild<Chart>() ?? part.ChartSpace?.Descendants<Chart>().FirstOrDefault();
        if (chart is null)
            return null;

        var plot = chart.PlotArea?.ChildElements.FirstOrDefault(e => e.LocalName.EndsWith("Chart", StringComparison.Ordinal));
        var chartType = plot?.LocalName ?? "chart";
        var title = chart.Title?.InnerText ?? alt;
        var series = new List<ChartSeries>();
        foreach (var item in chart.Descendants<DocumentFormat.OpenXml.Drawing.Charts.BarChartSeries>()
                     .Cast<OpenXmlElement>()
                     .Concat(chart.Descendants<LineChartSeries>())
                     .Concat(chart.Descendants<PieChartSeries>())
                     .Concat(chart.Descendants<AreaChartSeries>())
                     .Concat(chart.Descendants<ScatterChartSeries>()))
        {
            series.Add(ReadSeries(item));
        }

        if (series.Count == 0)
        {
            foreach (var item in chart.Descendants<OpenXmlElement>().Where(e => e.LocalName == "ser"))
                series.Add(ReadSeries(item));
        }

        var info = new ChartInfo
        {
            ChartType = chartType,
            Title = title ?? "",
            XAxis = ReadAxis(chart, "catAx", "dateAx"),
            YAxis = ReadAxis(chart, "valAx"),
            Legend = series.Select(s => s.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToArray(),
            Series = series.ToArray()
        };

        return NativeBlocks.Create(
            NextId(pageNumber),
            "",
            ElementType.Chart,
            string.IsNullOrWhiteSpace(title) ? chartType : title,
            bounds,
            NativeBlocks.Source("native-word-chart"),
            0,
            chart: info,
            confidence: series.Count > 0 ? 0.95 : 0.6);
    }

    private ChartSeries ReadSeries(OpenXmlElement series)
    {
        var name = series.Descendants<SeriesText>().FirstOrDefault()?.InnerText
            ?? series.Descendants<NumericValue>().FirstOrDefault()?.Text
            ?? "series";
        var categories = series.Descendants<CategoryAxisData>().SelectMany(c => c.Descendants<NumericValue>().Concat(c.Descendants<DocumentFormat.OpenXml.Drawing.Charts.StringPoint>().Select(p => new NumericValue(p.NumericValue?.Text ?? p.InnerText)))).ToList();
        var stringCats = series.Descendants<CategoryAxisData>().SelectMany(c => c.Descendants<DocumentFormat.OpenXml.Drawing.Charts.StringPoint>()).Select(p => p.InnerText).ToList();
        var values = series.Descendants<Values>().SelectMany(v => v.Descendants<NumericValue>()).Select(v => v.Text).ToList();
        if (values.Count == 0)
            values = series.Descendants<YValues>().SelectMany(v => v.Descendants<NumericValue>()).Select(v => v.Text).ToList();

        var points = new List<ChartPoint>();
        var count = Math.Max(values.Count, Math.Max(stringCats.Count, categories.Count));
        for (var i = 0; i < count; i++)
        {
            var category = i < stringCats.Count ? stringCats[i] : i < categories.Count ? categories[i].Text ?? "" : i.ToString(CultureInfo.InvariantCulture);
            double? y = null;
            if (i < values.Count && double.TryParse(values[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                y = parsed;
            points.Add(new ChartPoint
            {
                Category = category ?? "",
                X = new Nullable<double>(),
                Y = y.HasValue ? new Nullable<double>(y.Value) : new Nullable<double>(),
                Label = y?.ToString(CultureInfo.InvariantCulture) ?? "",
                ValueKind = y.HasValue ? ChartValueKind.Exact : ChartValueKind.Unknown,
                Confidence = y.HasValue ? 1 : 0.4,
                Bounds = BoundingBox.Empty,
                Provenance = NativeBlocks.Source("native-word-chart")
            });
        }

        return new ChartSeries { Name = name, Points = points.ToArray() };
    }

    private static ChartAxis ReadAxis(Chart chart, params string[] names)
    {
        var axis = chart.PlotArea?.ChildElements.FirstOrDefault(e => names.Contains(e.LocalName));
        var title = axis?.Descendants<DocumentFormat.OpenXml.Drawing.Charts.Title>().FirstOrDefault()?.InnerText ?? "";
        return new ChartAxis
        {
            Title = title,
            Unit = "",
            Minimum = new Nullable<double>(),
            Maximum = new Nullable<double>()
        };
    }

    private Block? ReadDiagram(Drawing drawing, BoundingBox bounds, int pageNumber, string alt)
    {
        var rel = drawing.Descendants<RelationshipIds>().FirstOrDefault();
        var dataId = rel?.DataPart?.Value;
        DiagramDataPart? part = null;
        if (!string.IsNullOrEmpty(dataId))
        {
            try { part = (DiagramDataPart)_main.GetPartById(dataId); }
            catch (ArgumentOutOfRangeException) { part = _main.DiagramDataParts.FirstOrDefault(); }
            catch (InvalidOperationException) { part = _main.DiagramDataParts.FirstOrDefault(); }
        }
        part ??= _main.DiagramDataParts.FirstOrDefault();
        if (part?.DataModelRoot is null)
        {
            return NativeBlocks.Create(
                NextId(pageNumber),
                "",
                ElementType.Diagram,
                string.IsNullOrWhiteSpace(alt) ? "diagram" : alt,
                bounds,
                NativeBlocks.Source("native-word-diagram"),
                0,
                diagram: new DiagramContent { Nodes = [], Edges = [] },
                confidence: 0.5);
        }

        var nodes = new List<DiagramNode>();
        foreach (var point in part.DataModelRoot.Descendants<Point>())
        {
            var id = point.ModelId?.Value ?? Guid.NewGuid().ToString("N");
            var label = point.InnerText?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(label) && point.Type?.Value != PointValues.Node)
                continue;
            nodes.Add(new DiagramNode
            {
                Id = id,
                Label = label,
                Bounds = bounds,
                Confidence = 0.9,
                Provenance = NativeBlocks.Source("native-word-diagram")
            });
        }

        var edges = new List<DiagramEdge>();
        foreach (var connection in part.DataModelRoot.Descendants<Connection>())
        {
            edges.Add(new DiagramEdge
            {
                From = connection.SourceId?.Value ?? "",
                To = connection.DestinationId?.Value ?? "",
                Label = connection.InnerText?.Trim() ?? "",
                Directed = true,
                Confidence = 0.9,
                Provenance = NativeBlocks.Source("native-word-diagram")
            });
        }

        return NativeBlocks.Create(
            NextId(pageNumber),
            "",
            ElementType.Diagram,
            string.Join(", ", nodes.Select(n => n.Label).Where(l => !string.IsNullOrWhiteSpace(l))),
            bounds,
            NativeBlocks.Source("native-word-diagram"),
            0,
            diagram: new DiagramContent { Nodes = nodes.ToArray(), Edges = edges.ToArray() },
            confidence: 0.9);
    }

    private FormField ReadControlField(SdtBlock control, PageLayout layout, double cursorY)
    {
        var properties = control.SdtProperties;
        var name = properties?.GetFirstChild<SdtAlias>()?.Val?.Value
            ?? properties?.GetFirstChild<Tag>()?.Val?.Value
            ?? "field";
        var text = string.Concat(control.Descendants<Text>().Select(t => t.Text)).Trim();
        var fieldType = ClassifyControl(properties);
        var options = properties?.Descendants<ListItem>().Select(i => i.DisplayText?.Value ?? i.Value?.Value ?? "").Where(v => v.Length > 0).ToArray() ?? [];
        var checkbox = properties?.Descendants<DocumentFormat.OpenXml.Office2010.Word.SdtContentCheckBox>().FirstOrDefault()
            ?? properties?.Descendants().FirstOrDefault(e => e.LocalName is "checkbox" or "checked");
        bool? selected = null;
        if (fieldType == FormFieldType.Checkbox)
        {
            var checkedValue = properties?.Descendants<DocumentFormat.OpenXml.Office2010.Word.Checked>().FirstOrDefault()?.Val?.Value;
            selected = checkedValue == DocumentFormat.OpenXml.Office2010.Word.OnOffValues.One
                || checkedValue == DocumentFormat.OpenXml.Office2010.Word.OnOffValues.True
                || string.Equals(text, "☒", StringComparison.Ordinal)
                || string.Equals(text, "true", StringComparison.OrdinalIgnoreCase);
        }

        return new FormField
        {
            Id = NextId(0),
            Name = name,
            Label = name,
            FieldType = fieldType,
            Value = text,
            Options = options,
            Selected = selected.HasValue ? new Nullable<bool>(selected.Value) : new Nullable<bool>(),
            IsEmpty = string.IsNullOrWhiteSpace(text) && selected is not true,
            Bounds = NativeBlocks.Box(layout.Left, cursorY, layout.ContentWidth, 18),
            LabelBounds = NativeBlocks.Box(layout.Left, cursorY, Math.Min(160, layout.ContentWidth), 18),
            Confidence = 1,
            Provenance = NativeBlocks.Source("native-word-form")
        };
    }

    private static FormFieldType ClassifyControl(SdtProperties? properties)
    {
        if (properties is null)
            return FormFieldType.Text;
        if (properties.Descendants().Any(e => e.LocalName is "checkbox"))
            return FormFieldType.Checkbox;
        if (properties.Descendants().Any(e => e.LocalName is "dropDownList" or "comboBox"))
            return FormFieldType.Choice;
        if (properties.Descendants().Any(e => e.LocalName is "picture"))
            return FormFieldType.Button;
        return FormFieldType.Text;
    }

    private List<RunFragment> ReadRuns(Paragraph paragraph)
    {
        var fragments = new List<RunFragment>();
        foreach (var child in paragraph.ChildElements)
        {
            if (child is Run run)
            {
                var text = string.Concat(run.Elements<Text>().Select(t => t.Text));
                if (run.Elements<TabChar>().Any())
                    text += "\t";
                if (string.IsNullOrEmpty(text))
                    continue;
                var props = run.RunProperties;
                var bold = props?.Bold is not null && props.Bold.Val?.Value != false;
                var italic = props?.Italic is not null && props.Italic.Val?.Value != false;
                var underline = props?.Underline is not null && props.Underline.Val?.Value != UnderlineValues.None;
                var font = props?.RunFonts?.Ascii?.Value ?? props?.RunFonts?.HighAnsi?.Value ?? "";
                var size = 11.0;
                if (props?.FontSize?.Val?.Value is string halfPoints && double.TryParse(halfPoints, NumberStyles.Float, CultureInfo.InvariantCulture, out var hp))
                    size = hp / 2.0;
                fragments.Add(new RunFragment(text, NativeBlocks.Format(bold, italic, underline, font, size), false, false));
                continue;
            }

            if (child.LocalName is "oMath" or "oMathPara")
            {
                var linear = MathText(child);
                if (linear.Length > 0)
                    fragments.Add(new RunFragment(linear, NativeBlocks.Format(false, false, false, "Cambria Math", 11), true, child.LocalName == "oMathPara"));
            }
        }

        if (fragments.Count == 0)
        {
            var fallback = string.Concat(paragraph.Descendants<Text>().Select(t => t.Text));
            var math = MathText(paragraph);
            if (!string.IsNullOrEmpty(fallback))
                fragments.Add(new RunFragment(fallback, NativeBlocks.Format(false, false, false, "", 11), false, false));
            else if (math.Length > 0)
                fragments.Add(new RunFragment(math, NativeBlocks.Format(false, false, false, "Cambria Math", 11), true, true));
        }

        return fragments;
    }

    private static string NormalizeFormat(NumberFormatValues? format)
    {
        if (format == NumberFormatValues.Decimal) return "decimal";
        if (format == NumberFormatValues.LowerLetter) return "lowerLetter";
        if (format == NumberFormatValues.UpperLetter) return "upperLetter";
        if (format == NumberFormatValues.LowerRoman) return "lowerRoman";
        if (format == NumberFormatValues.UpperRoman) return "upperRoman";
        if (format == NumberFormatValues.Bullet) return "bullet";
        return "decimal";
    }

    private static string MathText(OpenXmlElement element) =>
        string.Concat(element.Descendants().Where(node => node.LocalName == "t").Select(node => node.InnerText)).Trim();

    private static (double Points, int Level) ReadIndent(Paragraph paragraph)
    {
        var indent = paragraph.ParagraphProperties?.Indentation;
        static double Twips(string? value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed / 20.0 : 0;
        var left = Twips(indent?.Left?.Value) - Twips(indent?.Hanging?.Value) + Twips(indent?.FirstLine?.Value);
        if (left <= 1)
            return (0, 0);
        return (left, Math.Max(1, (int)Math.Round(left / 18.0)));
    }

    private string WithListLabel(Paragraph paragraph, string text)
    {
        var numbering = paragraph.ParagraphProperties?.NumberingProperties;
        var id = numbering?.NumberingId?.Val?.Value;
        if (id is null || !_numbering.TryGetValue(id.Value, out var levels) || levels.Length == 0)
            return text;
        var level = numbering?.NumberingLevelReference?.Val?.Value ?? 0;
        if (level < 0 || level >= levels.Length)
            level = 0;
        var key = (id.Value, level);
        var next = _counters.TryGetValue(key, out var current) ? current + 1 : levels[level].Start;
        _counters[key] = next;
        var label = Helix.Adapters.Language.ListMarkers.Render(levels[level].Format, next, levels[level].Bullet);
        if (text.StartsWith(label, StringComparison.Ordinal))
            return text;
        return string.IsNullOrWhiteSpace(text) ? label : label + " " + text;
    }

    private static TextSpan[] PlaceSpans(List<RunFragment> runs, BoundingBox bounds)
    {
        if (runs.Count == 0)
            return [];
        var total = Math.Max(1, runs.Sum(r => r.Text.Length));
        var spans = new TextSpan[runs.Count];
        var x = bounds.X;
        for (var i = 0; i < runs.Count; i++)
        {
            var width = bounds.Width * runs[i].Text.Length / total;
            spans[i] = NativeBlocks.Span(runs[i].Text, NativeBlocks.Box(x, bounds.Y, width, bounds.Height), NativeBlocks.Source("native-word"), runs[i].Formatting);
            x += width;
        }
        return spans;
    }

    private ElementType ClassifyParagraph(Paragraph paragraph, string style)
    {
        if (paragraph.ParagraphProperties?.NumberingProperties?.NumberingId?.Val?.Value is int)
            return ElementType.ListItem;
        if (StyleKinds.TryGetValue(style, out var kind))
            return kind;
        if (paragraph.ParagraphProperties?.OutlineLevel?.Val?.Value is int)
            return ElementType.Heading;
        return ElementType.Paragraph;
    }

    private static int HeadingLevel(Paragraph paragraph, string style)
    {
        if (HeadingLevels.TryGetValue(style, out var level))
            return level;
        if (paragraph.ParagraphProperties?.OutlineLevel?.Val?.Value is int outline)
            return outline + 1;
        return 0;
    }

    private bool IsOrdered(Paragraph paragraph)
    {
        var id = paragraph.ParagraphProperties?.NumberingProperties?.NumberingId?.Val?.Value;
        if (id is null)
            return false;
        if (!_numbering.TryGetValue(id.Value, out var levels) || levels.Length == 0)
            return false;
        var level = paragraph.ParagraphProperties?.NumberingProperties?.NumberingLevelReference?.Val?.Value ?? 0;
        if (level < 0 || level >= levels.Length)
            level = 0;
        return !string.Equals(levels[level].Format, "bullet", StringComparison.OrdinalIgnoreCase);
    }

    private void LoadNumbering()
    {
        var numbering = _main.NumberingDefinitionsPart?.Numbering;
        if (numbering is null)
            return;
        foreach (var instance in numbering.Elements<NumberingInstance>())
        {
            var id = instance.NumberID?.Value;
            var abstractId = instance.AbstractNumId?.Val?.Value;
            if (id is null || abstractId is null)
                continue;
            var abstractNum = numbering.Elements<AbstractNum>().FirstOrDefault(a => a.AbstractNumberId?.Value == abstractId);
            var levels = abstractNum?.Elements<DocumentFormat.OpenXml.Wordprocessing.Level>().Select(level =>
            {
                var format = NormalizeFormat(level.NumberingFormat?.Val?.Value);
                var start = level.StartNumberingValue?.Val?.Value ?? 1;
                var bullet = level.LevelText?.Val?.Value ?? "•";
                return new NumberLevel(format, start, bullet);
            }).ToArray() ?? [new NumberLevel("bullet", 1, "•")];
            _numbering[id.Value] = levels;
        }
    }

    private void FinishPage(ExtractedPage page, PageLayout layout)
    {
        foreach (var header in ReadHeaderFooter(true, page.Number, layout))
            page.Blocks.Insert(0, header);
        foreach (var footer in ReadHeaderFooter(false, page.Number, layout))
            page.Blocks.Add(footer);

        var textLength = page.Blocks.Where(b => b.Kind == "text").Sum(b => b.Text.Length);
        var images = page.Blocks.Where(b => b.Type == ElementType.Picture).Select(b => b.Bounds).ToArray();
        page.Recognition = textLength < Math.Max(1, _config.MinimumNativeTextLength)
            ? RecognitionMode.Full
            : images.Length > 0 ? RecognitionMode.Regions : RecognitionMode.Native;
        page.Regions = page.Recognition == RecognitionMode.Regions ? images : [];
        page.Width = layout.Width;
        page.Height = layout.Height;
    }

    private IEnumerable<Block> ReadHeaderFooter(bool header, int pageNumber, PageLayout layout)
    {
        IEnumerable<OpenXmlPart> parts = header ? _main.HeaderParts : _main.FooterParts;
        foreach (var part in parts)
        {
            var text = header
                ? string.Concat(((HeaderPart)part).Header?.Descendants<Text>().Select(t => t.Text) ?? []).Trim()
                : string.Concat(((FooterPart)part).Footer?.Descendants<Text>().Select(t => t.Text) ?? []).Trim();
            if (string.IsNullOrWhiteSpace(text))
                continue;
            var y = header ? 18 : layout.Height - 28;
            var bounds = NativeBlocks.Box(layout.Left, y, layout.ContentWidth, 14);
            yield return NativeBlocks.Create(
                NextId(pageNumber),
                "",
                header ? ElementType.Header : ElementType.Footer,
                text,
                bounds,
                NativeBlocks.Source(header ? "native-word-header" : "native-word-footer"),
                0,
                textContent: NativeBlocks.Text(0, [NativeBlocks.Line(text, bounds, [NativeBlocks.Span(text, bounds, _provenance, NativeBlocks.Format(false, false, false, "", 10))])]));
        }
    }

    private static bool HasPageBreak(Paragraph paragraph)
        => paragraph.ParagraphProperties?.Elements<PageBreakBefore>().Any() == true
           || paragraph.Descendants<Break>().Any(b => b.Type?.Value == BreakValues.Page);

    private static PageLayout ReadLayout(Body body)
    {
        var section = body.Elements<SectionProperties>().LastOrDefault()
            ?? body.Descendants<SectionProperties>().LastOrDefault();
        var size = section?.GetFirstChild<PageSize>();
        var margin = section?.GetFirstChild<PageMargin>();
        var width = Twips(size?.Width?.Value, 12240) / 20.0;
        var height = Twips(size?.Height?.Value, 15840) / 20.0;
        var left = Twips(margin?.Left?.Value, 1440) / 20.0;
        var right = Twips(margin?.Right?.Value, 1440) / 20.0;
        var top = Twips(margin?.Top?.Value, 1440) / 20.0;
        var bottom = Twips(margin?.Bottom?.Value, 1440) / 20.0;
        return new PageLayout(width, height, left, right, top, bottom, Math.Max(72, width - left - right));
    }

    private static double Twips(uint? value, uint fallback) => value ?? fallback;
    private static double Twips(int? value, int fallback) => value ?? fallback;

    private static int EstimateColumns(List<TableRow> rows)
    {
        var max = 1;
        foreach (var row in rows)
        {
            var count = 0;
            foreach (var cell in row.Elements<DocumentFormat.OpenXml.Wordprocessing.TableCell>())
                count += Math.Max(1, cell.TableCellProperties?.GridSpan?.Val?.Value ?? 1);
            max = Math.Max(max, count);
        }
        return max;
    }

    private static int CountVerticalSpan(List<TableRow> rows, int startRow, int column)
    {
        var span = 1;
        for (var r = startRow + 1; r < rows.Count; r++)
        {
            var cells = ExpandCells(rows[r]);
            if (column >= cells.Count)
                break;
            var merge = cells[column].TableCellProperties?.VerticalMerge;
            if (merge is null || merge.Val?.Value == MergedCellValues.Restart)
                break;
            span++;
        }
        return span;
    }

    private static List<DocumentFormat.OpenXml.Wordprocessing.TableCell> ExpandCells(TableRow row)
    {
        var cells = new List<DocumentFormat.OpenXml.Wordprocessing.TableCell>();
        foreach (var cell in row.Elements<DocumentFormat.OpenXml.Wordprocessing.TableCell>())
        {
            var span = Math.Max(1, cell.TableCellProperties?.GridSpan?.Val?.Value ?? 1);
            for (var i = 0; i < span; i++)
                cells.Add(cell);
        }
        return cells;
    }

    private static bool LooksLikeHeader(TableRow row)
        => row.Descendants<Bold>().Any();

    private ExtractedPage NewPage(int number, PageLayout layout) => new()
    {
        Number = number,
        Width = layout.Width,
        Height = layout.Height
    };

    private string NextId(int page) => $"w{page}-{++_blockSerial}";

    private bool IncludeImages() => !_config.IncludeFigureImages.HasValue || _config.IncludeFigureImages.Value;

    private static BoundingBox Union(IEnumerable<BoundingBox> boxes)
    {
        using var enumerator = boxes.GetEnumerator();
        if (!enumerator.MoveNext())
            return BoundingBox.Empty;
        var current = enumerator.Current;
        while (enumerator.MoveNext())
            current = current.Union(enumerator.Current);
        return current;
    }

    private static TextLine[] LinesOf(Block block) => block.TextContent?.Lines ?? [];

    private static void AssignOrder(List<ExtractedPage> pages)
    {
        foreach (var page in pages)
        {
            var order = 1;
            AssignOrder(page.Blocks, ref order);
        }
    }

    private static void AssignOrder(List<Block> blocks, ref int order)
    {
        foreach (var block in blocks)
        {
            block.ReadingOrder = order++;
            if (block.Children is { Length: > 0 })
            {
                var children = block.Children.ToList();
                AssignOrder(children, ref order);
                block.Children = children.ToArray();
            }
        }
    }

    private readonly record struct RunFragment(string Text, TextFormatting Formatting, bool Formula, bool Displayed);
    private readonly record struct PageLayout(double Width, double Height, double Left, double Right, double Top, double Bottom, double ContentWidth);
    private sealed class Cursor { public double Y; }
}

internal sealed class ExtractedPage
{
    public int Number { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public List<Block> Blocks { get; } = [];
    public RecognitionMode Recognition { get; set; } = RecognitionMode.Native;
    public BoundingBox[] Regions { get; set; } = [];
}
