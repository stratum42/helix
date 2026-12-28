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

        try
        {
            return Openers[(int)format](data, format, config, budget, runtime, ct);
        }
        catch (Exception ex) when (ex is not HelixException and not OperationCanceledException and not OutOfMemoryException)
        {
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Image could not be opened safely.", ex);
        }
    }

    private delegate IDocumentSource Opener(
        byte[] data, DetectedFormat format, HelixConfiguration config, SecurityBudget budget, ExecutionRuntime runtime, CancellationToken ct);

    private static readonly Opener[] Openers =
    [
        (_, _, _, _, _, _) => throw new HelixException(HelixErrorKind.UnsupportedFormat, "Image format is not recognized."),
        OpenRaster,
        OpenRaster,
        OpenTiff,
        OpenSvg
    ];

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

        var sources = new List<IDocumentSource>(pages.Count);
        var descriptors = new List<PageDescriptor>(pages.Count);
        try
        {
            var numbers = new HashSet<int>();
            foreach (var page in pages.OrderBy(p => p.PageNumber))
            {
                ct.ThrowIfCancellationRequested();
                if (page.Bytes is null || page.Bytes.Length == 0)
                    throw new HelixException(HelixErrorKind.UnsupportedFormat, "Supplied page image is empty.");
                if (!numbers.Add(page.PageNumber))
                    throw new HelixException(HelixErrorKind.InvalidConfiguration, "Supplied page numbers must be unique.");

                var source = Open(page.Bytes, config, budget, runtime, ct);
                sources.Add(source);
                if (source.Pages.Count != 1)
                    throw new HelixException(HelixErrorKind.UnsupportedFormat,
                        "Each supplied page image must contain exactly one page.");
                var descriptor = source.Pages[0];
                descriptors.Add(new PageDescriptor(descriptors.Count, page.PageNumber, descriptor.Width, descriptor.Height));
            }
            return new SuppliedImageSource(sources, descriptors);
        }
        catch
        {
            foreach (var source in sources)
                source.Dispose();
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
        byte[] data, DetectedFormat format, HelixConfiguration config, SecurityBudget budget, ExecutionRuntime runtime, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var pages = TiffDecoder.Validate(data, budget);
        for (var i = 0; i < pages.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var raster = TiffDecoder.DecodePage(data, i, runtime.Buffers, runtime.Kernels, runtime, ct);
        }
        return new TiffDocumentSource(data, pages, runtime);
    }

    private static IDocumentSource OpenSvg(
        byte[] data, DetectedFormat format, HelixConfiguration config, SecurityBudget budget, ExecutionRuntime runtime, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        budget.CheckPages(1);
        budget.AddEntries();
        var content = SvgDecoder.Validate(data, config, budget, runtime, 0, ct);
        budget.AddImage((long)Math.Ceiling(content.ViewportWidth), (long)Math.Ceiling(content.ViewportHeight));
        return new SvgDocumentSource(content, config, budget, runtime);
    }
}


internal sealed class RasterDocumentSource(
    byte[] data,
    DetectedFormat format,
    ImageHeader header,
    ExecutionRuntime runtime) : IDocumentSource
{
    private readonly PageDescriptor[] _pages = [new PageDescriptor(0, 1, header.Width, header.Height)];

    public DocumentKind Kind => FormatSignatures.ToKind(format) ?? DocumentKind.Jpeg;
    public string Format => FormatSignatures.Name(format);
    public IReadOnlyList<PageDescriptor> Pages => _pages;

    public SourcePage LoadPage(int index, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Ensure(index);
        return new SourcePage(_pages[0], [], RecognitionMode.Full, []);
    }

    public RenderedPage RenderPage(int index, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Ensure(index);
        var raster = JpegPngDecoder.Decode(data, format, runtime.Buffers, runtime.Kernels, runtime, cancellationToken);
        return new RenderedPage(raster, Transform.Identity);
    }

    public void Dispose() { }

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
    IReadOnlyList<IDocumentSource> sources,
    IReadOnlyList<PageDescriptor> pages) : IDocumentSource
{
    public DocumentKind Kind => DocumentKind.Images;
    public string Format => "images";
    public IReadOnlyList<PageDescriptor> Pages => pages;

    public SourcePage LoadPage(int index, CancellationToken cancellationToken)
    {
        Ensure(index);
        var page = sources[index].LoadPage(0, cancellationToken);
        return page with { Descriptor = pages[index] };
    }

    public RenderedPage RenderPage(int index, CancellationToken cancellationToken)
    {
        Ensure(index);
        return sources[index].RenderPage(0, cancellationToken);
    }

    public void Dispose()
    {
        foreach (var source in sources)
            source.Dispose();
    }

    private void Ensure(int index)
    {
        if ((uint)index >= (uint)sources.Count)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "Page index is out of range.");
    }
}
