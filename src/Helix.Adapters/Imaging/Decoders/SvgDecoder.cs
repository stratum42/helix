using System.Collections.Immutable;
using System.Globalization;
using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Runtime;
using SkiaSharp;
using Svg;
using Svg.Skia;
using Svg.Transforms;

namespace Helix.Adapters.Imaging.Decoders;

internal sealed record SvgPageContent(
    byte[] Sanitized,
    double ViewportWidth,
    double ViewportHeight,
    ImmutableArray<Block> Native,
    RecognitionMode Recognition,
    ImmutableArray<BoundingBox> RecognitionRegions);

internal static class SvgDecoder
{
    public static SvgPageContent Validate(
        ReadOnlySpan<byte> data,
        HelixConfiguration config,
        SecurityBudget budget,
        ExecutionRuntime runtime,
        int depth,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sanitized = SvgSanitizer.Sanitize(data, budget, depth);
        var (viewportWidth, viewportHeight) = SvgViewport.Read(sanitized);
        budget.CheckImage(viewportWidth, viewportHeight);

        using var svg = Load(sanitized);
        var document = svg.SourceDocument
            ?? throw new HelixException(HelixErrorKind.UnsupportedFormat, "SVG document could not be loaded.");

        var native = new List<Block>();
        var regions = new List<BoundingBox>();
        var viewport = ViewportTransform(document, viewportWidth, viewportHeight);
        Walk(document, viewport, native, regions, config, budget, runtime, depth, cancellationToken);

        var recognition = native.Count == 0
            ? RecognitionMode.Full
            : regions.Count == 0
                ? RecognitionMode.Native
                : RecognitionMode.Regions;

        return new SvgPageContent(
            sanitized,
            viewportWidth,
            viewportHeight,
            [.. native],
            recognition,
            [.. regions]);
    }

    public static Raster Render(
        SvgPageContent page,
        HelixConfiguration config,
        SecurityBudget budget,
        BufferPool pool,
        IPixelKernels kernels,
        ExecutionRuntime runtime,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var svg = Load(page.Sanitized);
        var picture = svg.Picture
            ?? throw new HelixException(HelixErrorKind.UnsupportedFormat, "SVG could not be rendered.");

        var scale = Math.Max(0.1, config.RasterizationDpi / 96.0);
        var width = Math.Max(1, (int)Math.Ceiling(page.ViewportWidth * scale));
        var height = Math.Max(1, (int)Math.Ceiling(page.ViewportHeight * scale));
        if ((long)width * height > budget.MaxPagePixels)
        {
            var factor = Math.Sqrt(budget.MaxPagePixels / (double)(width * (long)height));
            width = Math.Max(1, (int)Math.Floor(width * factor));
            height = Math.Max(1, (int)Math.Floor(height * factor));
        }

        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var surface = SKSurface.Create(info)
            ?? throw new HelixException(HelixErrorKind.InternalFailure, "SVG raster surface could not be created.");
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.White);
        canvas.Scale((float)(width / page.ViewportWidth), (float)(height / page.ViewportHeight));
        canvas.DrawPicture(picture);
        canvas.Flush();
        using var image = surface.Snapshot();
        using var bitmap = SKBitmap.FromImage(image)
            ?? throw new HelixException(HelixErrorKind.InternalFailure, "SVG raster snapshot failed.");
        return RasterBridge.FromBitmap(bitmap, pool, kernels, runtime, cancellationToken);
    }

    public static Raster DecodeAsImage(
        ReadOnlySpan<byte> data,
        SecurityBudget budget,
        ExecutionRuntime runtime,
        int depth,
        CancellationToken cancellationToken)
    {
        var config = HelixConfiguration.Default;
        config.MaxPagePixels = budget.MaxPagePixels;
        var page = Validate(data, config, budget, runtime, depth, cancellationToken);
        return Render(page, config, budget, runtime.Buffers, runtime.Kernels, runtime, cancellationToken);
    }

    private static SKSvg Load(byte[] sanitized)
    {
        var svg = new SKSvg();
        svg.Settings.EnableJavaScript = false;
        svg.Settings.EnableExternalJavaScript = false;
        svg.Settings.EnableBrokenImagePlaceholders = false;
        try
        {
            using var stream = new MemoryStream(sanitized, writable: false);
            svg.Load(stream);
            return svg;
        }
        catch (Exception ex) when (ex is not HelixException)
        {
            svg.Dispose();
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "SVG document could not be loaded.", ex);
        }
    }

    private static void Walk(
        SvgElement element,
        Transform parent,
        List<Block> native,
        List<BoundingBox> regions,
        HelixConfiguration config,
        SecurityBudget budget,
        ExecutionRuntime runtime,
        int depth,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsVisible(element)) return;

        var current = LocalTransform(element).Then(parent);
        switch (element)
        {
            case SvgText text:
                ExtractText(text, current, native);
                return;
            case SvgImage image:
                ExtractImage(image, current, native, regions, config, budget, runtime, depth, cancellationToken);
                return;
        }

        if (IsOutlinedOrShape(element) && element is not SvgFragment and not SvgGroup)
        {
            var bounds = ShapeBounds(element, current);
            if (bounds.Area > 4)
                regions.Add(bounds);
        }

        foreach (var child in element.Children)
            Walk(child, current, native, regions, config, budget, runtime, depth, cancellationToken);
    }

    private static void ExtractText(SvgTextBase text, Transform transform, List<Block> native)
    {
        var content = CollectText(text);
        if (string.IsNullOrWhiteSpace(content)) return;

        var fontSize = Unit(text.FontSize, 16);
        if (fontSize <= 0) fontSize = 16;
        var x = FirstUnit(text.X, 0);
        var y = FirstUnit(text.Y, fontSize);
        var width = Math.Max(fontSize, content.Length * fontSize * 0.55);
        var height = fontSize * 1.25;
        var local = BoundingBox.FromEdges(x, y - fontSize, x + width, y - fontSize + height);
        var bounds = transform.Map(local);
        var spans = new List<TextSpan>();
        CollectSpans(text, transform, fontSize, spans);
        native.Add(NativeBlocks.Paragraph(content.Trim(), bounds, "svg", spans));
    }

    private static void CollectSpans(SvgElement element, Transform transform, double fontSize, List<TextSpan> spans)
    {
        if (element is SvgTextSpan span)
        {
            var text = CollectText(span);
            if (!string.IsNullOrWhiteSpace(text))
            {
                var size = Unit(span.FontSize, fontSize);
                var x = FirstUnit(span.X, 0);
                var y = FirstUnit(span.Y, size);
                var width = Math.Max(size, text.Length * size * 0.55);
                var bounds = LocalTransform(span).Then(transform).Map(
                    BoundingBox.FromEdges(x, y - size, x + width, y - size + size * 1.25));
                spans.Add(new TextSpan
                {
                    Text = text.Trim(),
                    Bounds = bounds,
                    Confidence = 1,
                    Provenance = NativeBlocks.Source("svg"),
                    Formatting = new TextFormatting
                    {
                        Bold = span.FontWeight is SvgFontWeight.Bold or SvgFontWeight.W700 or SvgFontWeight.W800 or SvgFontWeight.W900,
                        Italic = span.FontStyle is SvgFontStyle.Italic or SvgFontStyle.Oblique,
                        Underline = span.TextDecoration == SvgTextDecoration.Underline,
                        FontName = span.FontFamily ?? "",
                        FontSize = size
                    }
                });
            }
        }

        foreach (var child in element.Children)
            CollectSpans(child, transform, fontSize, spans);
    }

    private static void ExtractImage(
        SvgImage image,
        Transform transform,
        List<Block> native,
        List<BoundingBox> regions,
        HelixConfiguration config,
        SecurityBudget budget,
        ExecutionRuntime runtime,
        int depth,
        CancellationToken cancellationToken)
    {
        var href = image.Href ?? "";
        if (!SvgSanitizer.TryDecodeDataUri(href, out var payload, out _))
            return;

        var x = Unit(image.X, 0);
        var y = Unit(image.Y, 0);
        var width = Unit(image.Width, 0);
        var height = Unit(image.Height, 0);
        Raster? decoded = null;
        try
        {
            decoded = RasterCodec.Decode(payload, budget, runtime, depth + 1);
            if (width <= 0) width = decoded.Width;
            if (height <= 0) height = decoded.Height;
            var bounds = transform.Map(BoundingBox.FromEdges(x, y, x + width, y + height));
            var png = RasterCodec.EncodePng(decoded);
            var alt = image.TryGetAttribute("aria-label", out var label) ? label : "";
            native.Add(NativeBlocks.Picture(alt ?? "", bounds, png, "svg"));
            regions.Add(bounds);
        }
        finally
        {
            decoded?.Dispose();
        }
    }

    private static string CollectText(SvgElement element)
    {
        if (element.Nodes is { Count: > 0 })
        {
            var builder = new System.Text.StringBuilder();
            foreach (var node in element.Nodes)
            {
                if (node is SvgElement child)
                    builder.Append(CollectText(child));
                else
                    builder.Append(node.Content);
            }
            return builder.ToString();
        }

        if (element is SvgTextBase text && !string.IsNullOrEmpty(text.Text))
            return text.Text;
        return element.Content ?? "";
    }

    private static Transform ViewportTransform(SvgFragment fragment, double viewportWidth, double viewportHeight)
    {
        var viewBox = fragment.ViewBox;
        if (viewBox.Width <= 0 || viewBox.Height <= 0)
            return Transform.Identity;

        var scaleX = viewportWidth / viewBox.Width;
        var scaleY = viewportHeight / viewBox.Height;
        var align = fragment.AspectRatio?.Align ?? SvgPreserveAspectRatio.xMidYMid;
        if (align != SvgPreserveAspectRatio.none)
        {
            var scale = fragment.AspectRatio?.Slice == true ? Math.Max(scaleX, scaleY) : Math.Min(scaleX, scaleY);
            scaleX = scaleY = scale;
        }

        var dx = AlignOffset(align, viewportWidth - viewBox.Width * scaleX, horizontal: true);
        var dy = AlignOffset(align, viewportHeight - viewBox.Height * scaleY, horizontal: false);
        return Transform.Translation(-viewBox.MinX, -viewBox.MinY)
            .Then(Transform.Scale(scaleX, scaleY))
            .Then(Transform.Translation(dx, dy));
    }

    private static double AlignOffset(SvgPreserveAspectRatio align, double leftover, bool horizontal)
    {
        var name = align.ToString();
        if (horizontal)
        {
            if (name.Contains("xMin", StringComparison.Ordinal)) return 0;
            if (name.Contains("xMax", StringComparison.Ordinal)) return leftover;
            return leftover / 2;
        }
        if (name.Contains("YMin", StringComparison.Ordinal)) return 0;
        if (name.Contains("YMax", StringComparison.Ordinal)) return leftover;
        return leftover / 2;
    }

    private static Transform LocalTransform(SvgElement element)
    {
        var transform = Transform.Identity;
        if (element.Transforms is null) return transform;
        foreach (var item in element.Transforms)
            transform = ToTransform(item).Then(transform);
        return transform;
    }

    private static Transform ToTransform(SvgTransform transform) => transform switch
    {
        SvgTranslate t => Transform.Translation(t.X, t.Y),
        SvgScale s => Transform.Scale(s.X, s.Y == 0 && s.X != 0 ? s.X : s.Y),
        SvgRotate r => Rotate(r),
        SvgMatrix m => Matrix(m),
        SvgSkew skew => Skew(skew.AngleX, skew.AngleY),
        SvgShear shear => Skew(shear.X, shear.Y),
        _ => Transform.Identity
    };

    private static Transform Rotate(SvgRotate rotate)
    {
        if (!float.IsFinite(rotate.Angle) || !float.IsFinite(rotate.CenterX) || !float.IsFinite(rotate.CenterY))
            return Transform.Identity;
        var radians = rotate.Angle * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var rotation = new Transform(cos, -sin, 0, sin, cos, 0, 0, 0, 1);
        if (rotate.CenterX == 0 && rotate.CenterY == 0) return rotation;
        return Transform.Translation(-rotate.CenterX, -rotate.CenterY)
            .Then(rotation)
            .Then(Transform.Translation(rotate.CenterX, rotate.CenterY));
    }

    private static Transform Matrix(SvgMatrix matrix)
    {
        var p = matrix.Points;
        if (p is null || p.Count < 6) return Transform.Identity;
        if (!float.IsFinite(p[0]) || !float.IsFinite(p[1]) || !float.IsFinite(p[2])
            || !float.IsFinite(p[3]) || !float.IsFinite(p[4]) || !float.IsFinite(p[5]))
            return Transform.Identity;
        return new Transform(p[0], p[2], p[4], p[1], p[3], p[5], 0, 0, 1);
    }

    private static Transform Skew(float angleX, float angleY)
    {
        var tx = Math.Tan(angleX * Math.PI / 180.0);
        var ty = Math.Tan(angleY * Math.PI / 180.0);
        return new Transform(1, tx, 0, ty, 1, 0, 0, 0, 1);
    }

    private static BoundingBox ShapeBounds(SvgElement element, Transform transform)
    {
        var box = element switch
        {
            SvgRectangle r => BoundingBox.FromEdges(Unit(r.X, 0), Unit(r.Y, 0), Unit(r.X, 0) + Unit(r.Width, 0), Unit(r.Y, 0) + Unit(r.Height, 0)),
            SvgCircle c => BoundingBox.FromEdges(Unit(c.CenterX, 0) - Unit(c.Radius, 0), Unit(c.CenterY, 0) - Unit(c.Radius, 0), Unit(c.CenterX, 0) + Unit(c.Radius, 0), Unit(c.CenterY, 0) + Unit(c.Radius, 0)),
            SvgEllipse e => BoundingBox.FromEdges(Unit(e.CenterX, 0) - Unit(e.RadiusX, 0), Unit(e.CenterY, 0) - Unit(e.RadiusY, 0), Unit(e.CenterX, 0) + Unit(e.RadiusX, 0), Unit(e.CenterY, 0) + Unit(e.RadiusY, 0)),
            SvgLine l => BoundingBox.FromEdges(Math.Min(Unit(l.StartX, 0), Unit(l.EndX, 0)), Math.Min(Unit(l.StartY, 0), Unit(l.EndY, 0)), Math.Max(Unit(l.StartX, 0), Unit(l.EndX, 0)), Math.Max(Unit(l.StartY, 0), Unit(l.EndY, 0))),
            _ => PathBounds(element)
        };
        return transform.Map(box);
    }

    private static BoundingBox PathBounds(SvgElement element)
    {
        if (element.TryGetAttribute("d", out var d) && !string.IsNullOrWhiteSpace(d))
        {
            var numbers = new List<double>();
            var token = new System.Text.StringBuilder();
            foreach (var ch in d)
            {
                if (char.IsDigit(ch) || ch is '.' or '-' or '+' or 'e' or 'E')
                    token.Append(ch);
                else if (token.Length > 0)
                {
                    if (double.TryParse(token.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
                        numbers.Add(n);
                    token.Clear();
                }
            }
            if (token.Length > 0 && double.TryParse(token.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var last))
                numbers.Add(last);
            if (numbers.Count >= 2)
            {
                var xs = numbers.Where((_, i) => i % 2 == 0).ToArray();
                var ys = numbers.Where((_, i) => i % 2 == 1).ToArray();
                return BoundingBox.FromEdges(xs.Min(), ys.Min(), xs.Max(), ys.Max());
            }
        }
        return BoundingBox.Empty;
    }

    private static bool IsOutlinedOrShape(SvgElement element) =>
        element is SvgPath;

    private static bool IsVisible(SvgElement element) =>
        !string.Equals(element.Display, "none", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(element.Visibility, "hidden", StringComparison.OrdinalIgnoreCase);

    private static double Unit(SvgUnit unit, double fallback) =>
        unit.IsEmpty || unit.IsNone ? fallback : unit.Type switch
        {
            SvgUnitType.Pixel or SvgUnitType.User or SvgUnitType.None => unit.Value,
            SvgUnitType.Point => unit.Value * 96.0 / 72.0,
            SvgUnitType.Pica => unit.Value * 16.0,
            SvgUnitType.Inch => unit.Value * 96.0,
            SvgUnitType.Centimeter => unit.Value * 96.0 / 2.54,
            SvgUnitType.Millimeter => unit.Value * 96.0 / 25.4,
            SvgUnitType.Em => unit.Value * fallback,
            _ => unit.Value == 0 ? fallback : unit.Value
        };

    private static double FirstUnit(SvgUnitCollection? values, double fallback)
    {
        if (values is null || SvgUnitCollection.IsNullOrEmpty(values)) return fallback;
        foreach (var value in values)
            return Unit(value, fallback);
        return fallback;
    }
}
