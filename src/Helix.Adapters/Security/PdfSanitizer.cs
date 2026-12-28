using UglyToad.PdfPig;
using UglyToad.PdfPig.Writer;

namespace Helix.Adapters.Security;

public static class PdfSanitizer
{
    public static byte[] Sanitize(byte[] bytes, LimitSettings limits)
    {
        try
        {
            var latin = System.Text.Encoding.Latin1.GetString(bytes);
            var needsRewrite = ContainsActiveContent(latin) || EmbeddedFileExceedsLimits(bytes, latin, limits);

            if (!needsRewrite)
            {
                using var probe = PdfDocument.Open(bytes);
                if (probe.NumberOfPages < 1)
                {
                    throw new AdapterException(AdapterFailureKind.ContentDisarm, "PDF contains no pages.");
                }
                return bytes;
            }

            using var document = PdfDocument.Open(bytes);
            var builder = new PdfDocumentBuilder();
            for (var page = 1; page <= document.NumberOfPages; page++)
            {
                builder.AddPage(document, page);
            }

            var rebuilt = builder.Build();
            using var check = PdfDocument.Open(rebuilt);
            if (check.NumberOfPages != document.NumberOfPages)
            {
                throw new AdapterException(AdapterFailureKind.ContentDisarm, "Sanitized PDF page count changed unexpectedly.");
            }

            var rebuiltText = System.Text.Encoding.Latin1.GetString(rebuilt);
            if (ContainsActiveContent(rebuiltText))
            {
                throw new AdapterException(AdapterFailureKind.ContentDisarm, "PDF active content could not be removed.");
            }

            return rebuilt;
        }
        catch (AdapterException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new AdapterException(AdapterFailureKind.ContentDisarm, "PDF document could not be sanitized.", ex);
        }
    }

    public static bool ContainsActiveContent(string latin) =>
        latin.Contains("/JavaScript", StringComparison.Ordinal)
        || latin.Contains("/JS", StringComparison.Ordinal)
        || latin.Contains("/Launch", StringComparison.Ordinal);

    private static bool EmbeddedFileExceedsLimits(byte[] bytes, string latin, LimitSettings limits)
    {
        if (!latin.Contains("/EmbeddedFile", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            using var document = PdfDocument.Open(bytes);
            if (!document.Advanced.TryGetEmbeddedFiles(out var files) || files is null)
            {
                return false;
            }

            foreach (var file in files)
            {
                var size = file.Bytes.Length;
                if (size > limits.MaxUncompressedBytes)
                {
                    return true;
                }
            }
        }
        catch (Exception)
        {
            return true;
        }

        return false;
    }
}
