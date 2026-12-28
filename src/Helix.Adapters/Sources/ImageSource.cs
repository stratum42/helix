using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Imaging;
using Helix.Adapters.Imaging.Decoders;
using Helix.Adapters.Runtime;

namespace Helix.Adapters.Sources;

public static class ImageSource
{
    public static DocumentKind? Detect(ReadOnlySpan<byte> data) =>
        FormatSignatures.ToKind(FormatSignatures.Detect(data));

    public static IDocumentSource Open(
        byte[] data,
        HelixConfiguration config,
        SecurityBudget budget,
        ExecutionRuntime runtime,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(runtime);
        ct.ThrowIfCancellationRequested();
        budget.CheckInput(data.Length);

        var format = FormatSignatures.Detect(data);
        if (format == DetectedFormat.Unknown)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "Image format is not recognized.");

        return format switch
        {
            DetectedFormat.Jpeg or DetectedFormat.Png => OpenRaster(data, format, config, budget, runtime, ct),
            DetectedFormat.Tiff => OpenTiff(data, config, budget, runtime, ct),
            DetectedFormat.Svg => OpenSvg(data, config, budget, runtime, ct),
            _ => throw new HelixException(HelixErrorKind.UnsupportedFormat, "Image format is not recognized.")
        };
    }

    public static IDocumentSource OpenSupplied(
        IReadOnlyList<PageImage> pages,
        HelixConfiguration config,
        SecurityBudget budget,
        ExecutionRuntime runtime,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(runtime);
        ct.ThrowIfCancellationRequested();
        budget.CheckPages(pages.Count);

        var decoded = new List<SuppliedPage>(pages.Count);
        try
        {
            foreach (var page in pages.OrderBy(p => p.PageNumber))
            {
                ct.ThrowIfCancellationRequested();
                if (page.Bytes is null || page.Bytes.Length == 0)
                    throw new HelixException(HelixErrorKind.UnsupportedFormat, "Supplied page image is empty.");
                budget.CheckInput(page.Bytes.Length);
                var format = FormatSignatures.Detect(page.Bytes);
                if (format == DetectedFormat.Unknown)
                    throw new HelixException(HelixErrorKind.UnsupportedFormat, "Supplied page image format is not recognized.");
                var header = HeaderInspector.Inspect(format, page.Bytes);
                budget.AddImage(header.Width, header.Height);
                budget.AddEntries();
                decoded.Add(new SuppliedPage(page.PageNumber, page.Bytes, format, header));
            }

            return new SuppliedImageSource(decoded, config, budget, runtime);
        }
        catch
        {
            throw;
        }
    }

    private static IDocumentSource OpenRaster(
        byte[] data, DetectedFormat format, HelixConfiguration config, SecurityBudget budget, ExecutionRuntime runtime, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var header = HeaderInspector.Inspect(format, data);
        budget.CheckPages(1);
        budget.AddImage(header.Width, header.Height);
        budget.AddEntries();
        using (var raster = JpegPngDecoder.Decode(data, format, runtime.Buffers, runtime.Kernels, runtime, ct))
            header = new ImageHeader(raster.Width, raster.Height, 1);
        return new RasterDocumentSource(data, format, header, runtime);
    }

    private static IDocumentSource OpenTiff(
        byte[] data, HelixConfiguration config, SecurityBudget budget, ExecutionRuntime runtime, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var pages = TiffDecoder.Validate(data, budget);
        foreach (var page in pages)
        {
            ct.ThrowIfCancellationRequested();
            using var raster = TiffDecoder.DecodePage(data, pages.ToList().IndexOf(page), runtime.Buffers, runtime.Kernels, runtime, ct);
        }
        return new TiffDocumentSource(data, pages, runtime);
    }

    private static IDocumentSource OpenSvg(
        byte[] data, HelixConfiguration config, SecurityBudget budget, ExecutionRuntime runtime, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        budget.CheckPages(1);
        budget.AddEntries();
        var content = SvgDecoder.Validate(data, config, budget, runtime, 0, ct);
        budget.AddImage((long)Math.Ceiling(content.ViewportWidth), (long)Math.Ceiling(content.ViewportHeight));
        return new SvgDocumentSource(content, config, budget, runtime);
    }
}

internal sealed record SuppliedPage(int Number, byte[] Bytes, DetectedFormat Format, ImageHeader Header);

internal sealed class RasterDocumentSource(
    byte[] data,
    DetectedFormat format,
    ImageHeader header,
    ExecutionRuntime runtime) : IDocumentSource
{
    private PageDescriptor[] _pages = [new PageDescriptor(0, 1, header.Width, header.Height)];

    public DocumentKind Kind => FormatSignatures.ToKind(format) ?? DocumentKind.Jpeg;
    public string Format => FormatSignatures.Name(format);
    public IReadOnlyList<PageDescriptor> Pages => _pages;

    public SourcePage LoadPage(int index, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Ensure(index);
        using var raster = Render(cancellationToken);
        _pages[0] = new PageDescriptor(0, 1, raster.Width, raster.Height);
        return new SourcePage(_pages[0], [], RecognitionMode.Full, []);
    }

    public RenderedPage RenderPage(int index, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Ensure(index);
        return new RenderedPage(Render(cancellationToken), Transform.Identity);
    }

    public void Dispose() { }

    private Raster Render(CancellationToken cancellationToken) =>
        JpegPngDecoder.Decode(data, format, runtime.Buffers, runtime.Kernels, runtime, cancellationToken);

    private static void Ensure(int index)
    {
        if (index != 0)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "Page index is out of range.");
    }
}

internal sealed class TiffDocumentSource(
    byte[] data,
    IReadOnlyList<TiffPageHeader> pages,
    ExecutionRuntime runtime) : IDocumentSource
{
    public DocumentKind Kind => DocumentKind.Tiff;
    public string Format => "tiff";
    public IReadOnlyList<PageDescriptor> Pages { get; } = pages
        .Select((page, index) =>
        {
            var (width, height) = Orientation.OrientedSize(page.Width, page.Height, page.Orientation);
            return new PageDescriptor(index, index + 1, width, height);
        })
        .ToArray();

    public SourcePage LoadPage(int index, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Ensure(index);
        return new SourcePage(Pages[index], [], RecognitionMode.Full, []);
    }

    public RenderedPage RenderPage(int index, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Ensure(index);
        var raster = TiffDecoder.DecodePage(data, index, runtime.Buffers, runtime.Kernels, runtime, cancellationToken);
        return new RenderedPage(raster, Transform.Identity);
    }

    public void Dispose() { }

    private void Ensure(int index)
    {
        if ((uint)index >= (uint)pages.Count)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "Page index is out of range.");
    }
}

internal sealed class SvgDocumentSource(
    SvgPageContent content,
    HelixConfiguration config,
    SecurityBudget budget,
    ExecutionRuntime runtime) : IDocumentSource
{
    public DocumentKind Kind => DocumentKind.Svg;
    public string Format => "svg";
    public IReadOnlyList<PageDescriptor> Pages { get; } =
        [new PageDescriptor(0, 1, content.ViewportWidth, content.ViewportHeight)];

    public SourcePage LoadPage(int index, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (index != 0)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "Page index is out of range.");
        return new SourcePage(Pages[0], content.Native, content.Recognition, content.RecognitionRegions);
    }

    public RenderedPage RenderPage(int index, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (index != 0)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "Page index is out of range.");
        var raster = SvgDecoder.Render(content, config, budget, runtime.Buffers, runtime.Kernels, runtime, cancellationToken);
        var toPage = Transform.Scale(content.ViewportWidth / raster.Width, content.ViewportHeight / raster.Height);
        return new RenderedPage(raster, toPage);
    }

    public void Dispose() { }
}

internal sealed class SuppliedImageSource(
    IReadOnlyList<SuppliedPage> pages,
    HelixConfiguration config,
    SecurityBudget budget,
    ExecutionRuntime runtime) : IDocumentSource
{
    public DocumentKind Kind => DocumentKind.Images;
    public string Format => "images";
    public IReadOnlyList<PageDescriptor> Pages { get; } = pages
        .Select((page, index) => new PageDescriptor(index, page.Number, page.Header.Width, page.Header.Height))
        .ToArray();

    public SourcePage LoadPage(int index, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Ensure(index);
        if (pages[index].Format == DetectedFormat.Svg)
        {
            var content = SvgDecoder.Validate(pages[index].Bytes, config, budget, runtime, 0, cancellationToken);
            return new SourcePage(
                new PageDescriptor(index, pages[index].Number, content.ViewportWidth, content.ViewportHeight),
                content.Native,
                content.Recognition,
                content.RecognitionRegions);
        }
        return new SourcePage(Pages[index], [], RecognitionMode.Full, []);
    }

    public RenderedPage RenderPage(int index, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Ensure(index);
        var page = pages[index];
        if (page.Format == DetectedFormat.Svg)
        {
            var content = SvgDecoder.Validate(page.Bytes, config, budget, runtime, 0, cancellationToken);
            var raster = SvgDecoder.Render(content, config, budget, runtime.Buffers, runtime.Kernels, runtime, cancellationToken);
            return new RenderedPage(raster, Transform.Scale(content.ViewportWidth / raster.Width, content.ViewportHeight / raster.Height));
        }
        if (page.Format == DetectedFormat.Tiff)
        {
            var raster = TiffDecoder.DecodePage(page.Bytes, 0, runtime.Buffers, runtime.Kernels, runtime, cancellationToken);
            return new RenderedPage(raster, Transform.Identity);
        }
        var decoded = JpegPngDecoder.Decode(page.Bytes, page.Format, runtime.Buffers, runtime.Kernels, runtime, cancellationToken);
        return new RenderedPage(decoded, Transform.Identity);
    }

    public void Dispose() { }

    private void Ensure(int index)
    {
        if ((uint)index >= (uint)pages.Count)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "Page index is out of range.");
    }
}
