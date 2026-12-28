namespace Helix.Adapters.Security;

public static class SecurityGate
{
    public static SanitizedDocument InspectAndSanitize(byte[] bytes, LimitSettings limits)
    {
        if (bytes.Length >= 4 && bytes[0] == (byte)'P' && bytes[1] == (byte)'K')
        {
            LimitInspector.InspectZip(bytes, limits);
            var sanitized = WordSanitizer.Sanitize(bytes);
            LimitInspector.InspectZip(sanitized, limits);
            return new SanitizedDocument { Format = "docx", Bytes = sanitized };
        }

        if (bytes.Length >= 5 && bytes[0] == (byte)'%' && bytes[1] == (byte)'P' && bytes[2] == (byte)'D' && bytes[3] == (byte)'F')
        {
            LimitInspector.InspectPdf(bytes, limits);
            var sanitized = PdfSanitizer.Sanitize(bytes, limits);
            LimitInspector.InspectPdf(sanitized, limits);
            return new SanitizedDocument { Format = "pdf", Bytes = sanitized };
        }

        throw new AdapterException(AdapterFailureKind.UnsupportedFormat, "Only .docx and PDF documents are supported.");
    }
}
