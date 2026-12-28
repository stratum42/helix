using Helix.Adapters.Contracts;

namespace Helix.Adapters.Imaging.Decoders;

internal enum DetectedFormat
{
    Unknown = 0,
    Jpeg = 1,
    Png = 2,
    Tiff = 3,
    Svg = 4
}

/// <summary>Content-signature detection for raster and SVG inputs.</summary>
internal static class FormatSignatures
{
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static readonly DocumentKind?[] KindByFormat =
    [
        null,
        DocumentKind.Jpeg,
        DocumentKind.Png,
        DocumentKind.Tiff,
        DocumentKind.Svg
    ];

    private static readonly string[] FormatNames =
    [
        "",
        "jpeg",
        "png",
        "tiff",
        "svg"
    ];

    public static DetectedFormat Detect(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return DetectedFormat.Jpeg;
        if (data.Length >= 8 && data[..8].SequenceEqual(PngMagic))
            return DetectedFormat.Png;
        if (IsTiff(data))
            return DetectedFormat.Tiff;
        if (LooksLikeSvg(data))
            return DetectedFormat.Svg;
        return DetectedFormat.Unknown;
    }

    public static DocumentKind? ToKind(DetectedFormat format) => KindByFormat[(int)format];

    public static string Name(DetectedFormat format) => FormatNames[(int)format];

    public static bool IsTiff(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) return false;
        var le = data[0] == (byte)'I' && data[1] == (byte)'I';
        var be = data[0] == (byte)'M' && data[1] == (byte)'M';
        if (!le && !be) return false;
        var magic = le ? data[2] | (data[3] << 8) : (data[2] << 8) | data[3];
        return magic is 42 or 43;
    }

    public static bool LooksLikeSvg(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return false;
        var text = DecodePrefix(data);
        if (text.Length == 0) return false;
        var i = 0;
        while (i < text.Length)
        {
            SkipWhitespace(text, ref i);
            if (i >= text.Length) return false;
            if (StartsWith(text, i, "<?"))
            {
                var end = text.IndexOf("?>", i, StringComparison.Ordinal);
                if (end < 0) return false;
                i = end + 2;
                continue;
            }
            if (StartsWith(text, i, "<!--"))
            {
                var end = text.IndexOf("-->", i, StringComparison.Ordinal);
                if (end < 0) return false;
                i = end + 3;
                continue;
            }
            if (StartsWith(text, i, "<!DOCTYPE") || StartsWith(text, i, "<!doctype"))
            {
                var end = SkipDoctype(text, i);
                if (end < 0) return false;
                i = end;
                continue;
            }
            return StartsWith(text, i, "<svg") || StartsWith(text, i, "<SVG");
        }
        return false;
    }

    private static string DecodePrefix(ReadOnlySpan<byte> data)
    {
        var span = data.Length > 4096 ? data[..4096] : data;
        if (span.Length >= 2 && span[0] == 0xFF && span[1] == 0xFE)
            return System.Text.Encoding.Unicode.GetString(span[2..]);
        if (span.Length >= 2 && span[0] == 0xFE && span[1] == 0xFF)
            return System.Text.Encoding.BigEndianUnicode.GetString(span[2..]);
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];
        return System.Text.Encoding.UTF8.GetString(span);
    }

    private static int SkipDoctype(string text, int start)
    {
        var depth = 0;
        var quote = '\0';
        for (var i = start; i < text.Length; i++)
        {
            var ch = text[i];
            if (quote != '\0')
            {
                if (ch == quote) quote = '\0';
                continue;
            }
            if (ch is '"' or '\'') quote = ch;
            else if (ch == '[') depth++;
            else if (ch == ']') depth = Math.Max(0, depth - 1);
            else if (ch == '>' && depth == 0) return i + 1;
        }
        return -1;
    }

    private static void SkipWhitespace(string text, ref int i)
    {
        while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
    }

    private static bool StartsWith(string text, int index, string value) =>
        index + value.Length <= text.Length &&
        string.Compare(text, index, value, 0, value.Length, StringComparison.OrdinalIgnoreCase) == 0;
}
