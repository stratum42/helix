using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Runtime;
using Helix.Adapters.Security;

namespace Helix.Adapters.Sources;

/// <summary>Opens a Word package after validation and sanitization.</summary>
public static class WordSource
{
    public static IDocumentSource Open(byte[] data, HelixConfiguration config, SecurityBudget budget, ExecutionRuntime runtime, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(runtime);
        config ??= HelixConfiguration.Default;
        ct.ThrowIfCancellationRequested();

        var sanitized = DocumentSecurity.PrepareWord(data, budget, ct);
        return WordDocumentSource.Create(sanitized, config, budget, runtime, ct);
    }
}

internal sealed class WordDocumentSource : IDocumentSource
{
    private readonly HelixConfiguration _config;
    private readonly SecurityBudget _budget;
    private readonly ExecutionRuntime _runtime;
    private readonly object _gate = new();
    private readonly MemoryStream _stream;
    private readonly WordprocessingDocument _document;
    private readonly IReadOnlyList<ExtractedPage> _pages;
    private bool _disposed;

    private WordDocumentSource(
        HelixConfiguration config,
        SecurityBudget budget,
        ExecutionRuntime runtime,
        MemoryStream stream,
        WordprocessingDocument document,
        IReadOnlyList<ExtractedPage> pages)
    {
        _config = config;
        _budget = budget;
        _runtime = runtime;
        _stream = stream;
        _document = document;
        _pages = pages;
        Pages = pages.Select((page, index) => new PageDescriptor(index, page.Number, page.Width, page.Height)).ToArray();
    }

    public DocumentKind Kind => DocumentKind.Docx;
    public string Format => "docx";
    public IReadOnlyList<PageDescriptor> Pages { get; }

    public static WordDocumentSource Create(byte[] bytes, HelixConfiguration config, SecurityBudget budget, ExecutionRuntime runtime, CancellationToken ct)
    {
        var stream = new MemoryStream(bytes, writable: false);
        WordprocessingDocument? document = null;
        try
        {
            document = WordprocessingDocument.Open(stream, false);
            var extractor = new WordExtractor(document, config, budget);
            var pages = extractor.Extract(ct);
            return new WordDocumentSource(config, budget, runtime, stream, document, pages);
        }
        catch
        {
            document?.Dispose();
            stream.Dispose();
            throw;
        }
    }

    public SourcePage LoadPage(int index, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if ((uint)index >= (uint)_pages.Count)
            throw new HelixException(HelixErrorKind.InternalFailure, $"Page index {index} is out of range.");

        lock (_gate)
        {
            var page = _pages[index];
            return new SourcePage(
                Pages[index],
                page.Blocks.ToImmutableArray(),
                page.Recognition,
                page.Regions.ToImmutableArray());
        }
    }

    public RenderedPage RenderPage(int index, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if ((uint)index >= (uint)_pages.Count)
            throw new HelixException(HelixErrorKind.InternalFailure, $"Page index {index} is out of range.");

        var page = Pages[index];
        var dpi = Math.Max(36, _config.RasterizationDpi);
        var scale = dpi / 72.0;
        var width = Math.Max(1, (int)Math.Ceiling(page.Width * scale));
        var height = Math.Max(1, (int)Math.Ceiling(page.Height * scale));
        if ((long)width * height > _budget.MaxPagePixels)
        {
            var factor = Math.Sqrt(_budget.MaxPagePixels / (double)(width * height));
            scale *= factor;
            width = Math.Max(1, (int)Math.Ceiling(page.Width * scale));
            height = Math.Max(1, (int)Math.Ceiling(page.Height * scale));
        }

        _budget.CheckImage(width, height);
        var raster = Raster.Create(_runtime.Buffers, width, height, clear: true);
        return new RenderedPage(raster, Transform.Scale(1.0 / scale, 1.0 / scale));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _document.Dispose();
        _stream.Dispose();
    }
}
