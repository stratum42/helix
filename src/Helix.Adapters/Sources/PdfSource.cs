using System.Collections.Immutable;
using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Runtime;
using Helix.Adapters.Security;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Rendering.Skia;

namespace Helix.Adapters.Sources;

/// <summary>Opens a PDF after validation and object-level sanitization.</summary>
public static class PdfSource
{
    public static IDocumentSource Open(byte[] data, HelixConfiguration config, SecurityBudget budget, ExecutionRuntime runtime, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(runtime);
        config ??= HelixConfiguration.Default;
        ct.ThrowIfCancellationRequested();

        var sanitized = DocumentSecurity.PreparePdf(data, budget, ct);
        return PdfDocumentSource.Create(sanitized, config, budget, runtime, ct);
    }
}

internal sealed class PdfDocumentSource : IDocumentSource
{
    private readonly HelixConfiguration _config;
    private readonly SecurityBudget _budget;
    private readonly ExecutionRuntime _runtime;
    private readonly object _gate = new();
    private readonly PdfDocument _document;
    private readonly PdfExtractor _extractor;
    private bool _disposed;

    private PdfDocumentSource(HelixConfiguration config, SecurityBudget budget, ExecutionRuntime runtime, PdfDocument document)
    {
        _config = config;
        _budget = budget;
        _runtime = runtime;
        _document = document;
        _extractor = new PdfExtractor(document, config, budget);
        var pages = new PageDescriptor[document.NumberOfPages];
        for (var i = 0; i < pages.Length; i++)
        {
            var page = document.GetPage(i + 1);
            pages[i] = new PageDescriptor(i, i + 1, page.Width, page.Height);
        }
        Pages = pages;
    }

    public DocumentKind Kind => DocumentKind.Pdf;
    public string Format => "pdf";
    public IReadOnlyList<PageDescriptor> Pages { get; }

    public static PdfDocumentSource Create(byte[] bytes, HelixConfiguration config, SecurityBudget budget, ExecutionRuntime runtime, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        PdfDocument? document = null;
        try
        {
            document = PdfDocument.Open(bytes, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
            budget.CheckPages(document.NumberOfPages);
            document.AddSkiaPageFactory();
            return new PdfDocumentSource(config, budget, runtime, document);
        }
        catch (HelixException)
        {
            document?.Dispose();
            throw;
        }
        catch (UglyToad.PdfPig.Exceptions.PdfDocumentEncryptedException ex)
        {
            document?.Dispose();
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Encrypted PDF documents are not supported.", ex);
        }
        catch (PdfDocumentFormatException ex)
        {
            document?.Dispose();
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "PDF document could not be opened.", ex);
        }
        catch
        {
            document?.Dispose();
            throw;
        }
    }

    public SourcePage LoadPage(int index, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if ((uint)index >= (uint)Pages.Count)
            throw new HelixException(HelixErrorKind.InternalFailure, $"Page index {index} is out of range.");

        lock (_gate)
        {
            var extracted = _extractor.Extract(index + 1, cancellationToken);
            return new SourcePage(
                Pages[index],
                extracted.Blocks.ToImmutableArray(),
                extracted.Recognition,
                extracted.Regions.ToImmutableArray());
        }
    }

    public RenderedPage RenderPage(int index, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if ((uint)index >= (uint)Pages.Count)
            throw new HelixException(HelixErrorKind.InternalFailure, $"Page index {index} is out of range.");

        lock (_gate)
        {
            return PdfRenderer.Render(_document, index + 1, _config, _budget, _runtime, cancellationToken);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _document.Dispose();
    }
}
