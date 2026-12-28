using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Runtime;

namespace Helix.Adapters.Sources;

public static class DocumentSources
{
    private delegate IDocumentSource Opener(
        byte[] data, HelixConfiguration configuration, SecurityBudget budget, ExecutionRuntime runtime, CancellationToken cancellationToken);

    private static readonly Opener[] Openers =
    [
        WordSource.Open,
        PdfSource.Open,
        ImageSource.Open,
        ImageSource.Open,
        ImageSource.Open,
        ImageSource.Open,
        (_, _, _, _, _) => throw new HelixException(HelixErrorKind.UnsupportedFormat, "Supplied images require the image collection entry point."),
        EmailSource.Open
    ];

    public static DocumentKind Detect(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 4 && data[0] == (byte)'P' && data[1] == (byte)'K'
            && ((data[2] == 3 && data[3] == 4) || (data[2] == 5 && data[3] == 6)))
            return DocumentKind.Docx;
        if (data.StartsWith("%PDF-"u8))
            return DocumentKind.Pdf;
        if (ImageSource.Detect(data) is { } image)
            return image;
        if (EmailSource.LooksLikeEmail(data))
            return DocumentKind.Email;
        throw new HelixException(HelixErrorKind.UnsupportedFormat,
            "Supported document formats are DOCX, PDF, JPEG, PNG, TIFF, SVG, and EML.");
    }

    public static IDocumentSource Open(
        byte[] data, HelixConfiguration configuration, SecurityBudget budget, ExecutionRuntime runtime, CancellationToken cancellationToken)
    {
        budget.CheckInput(data.LongLength);
        var kind = Detect(data);
        try
        {
            return Openers[(int)kind](data, configuration, budget, runtime, cancellationToken);
        }
        catch (Exception ex) when (ex is not HelixException and not OperationCanceledException and not OutOfMemoryException)
        {
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Document could not be opened safely.", ex);
        }
    }

    public static string Name(DocumentKind kind) => Names[(int)kind];

    private static readonly string[] Names = ["docx", "pdf", "jpeg", "png", "tiff", "svg", "images", "eml"];
}
