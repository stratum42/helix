using Helix;
using Helix.Adapters.Contracts;

namespace Helix.Adapters.Security;

/// <summary>Validates and sanitizes Word and PDF inputs once per open.</summary>
public static class DocumentSecurity
{
    public static byte[] PrepareWord(byte[] data, SecurityBudget budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(budget);
        budget.CheckInput(data.LongLength);
        if (!ByteScan.IsZip(data))
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "Word documents must be Office Open XML packages.");

        LimitInspector.InspectZip(data, budget, depth: 0, account: true, cancellationToken);
        var sanitized = WordSanitizer.Sanitize(data, cancellationToken);
        LimitInspector.InspectZip(sanitized, budget, depth: 0, account: false, cancellationToken);
        return sanitized;
    }

    public static byte[] PreparePdf(byte[] data, SecurityBudget budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(budget);
        budget.CheckInput(data.LongLength);
        if (!ByteScan.IsPdf(data))
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "Input is not a PDF document.");

        LimitInspector.InspectPdf(data, budget, depth: 0, account: true, cancellationToken);
        var sanitized = PdfSanitizer.Sanitize(data, budget, cancellationToken);
        LimitInspector.InspectPdf(sanitized, budget, depth: 0, account: false, cancellationToken);
        if (PdfSanitizer.ContainsActiveContent(sanitized))
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "PDF active content could not be removed.");
        return sanitized;
    }
}
