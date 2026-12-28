using System.Buffers;
using System.Text;

namespace Helix.Adapters.Security;

/// <summary>Span-based scanners that never materialize a full-document string.</summary>
internal static class ByteScan
{
    private static readonly SearchValues<byte> PdfWhitespace = SearchValues.Create(" \t\r\n\f\0"u8);
    private static readonly SearchValues<byte> PdfDelimiters = SearchValues.Create(" \t\r\n\f\0()<>[]{}/%"u8);

    public static int IndexOf(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle, int start = 0)
    {
        if (start < 0 || start >= haystack.Length)
            return -1;
        var relative = haystack[start..].IndexOf(needle);
        return relative < 0 ? -1 : start + relative;
    }

    public static int LastIndexOf(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
        => haystack.LastIndexOf(needle);

    public static bool StartsWith(ReadOnlySpan<byte> data, ReadOnlySpan<byte> prefix)
        => data.StartsWith(prefix);

    public static bool IsPdf(ReadOnlySpan<byte> data)
    {
        var limit = Math.Min(data.Length, 1024);
        return IndexOf(data[..limit], "%PDF"u8) >= 0;
    }

    public static bool IsZip(ReadOnlySpan<byte> data)
        => data.Length >= 4 && data[0] == (byte)'P' && data[1] == (byte)'K'
           && (data[2] == 3 || data[2] == 5 || data[2] == 7)
           && (data[3] == 4 || data[3] == 6 || data[3] == 8);

    public static int CountPdfObjects(ReadOnlySpan<byte> data)
    {
        var count = 0;
        var index = 0;
        while (true)
        {
            var at = IndexOf(data, " obj"u8, index);
            if (at < 0)
                return count;
            if (at > 0 && IsDigit(data[at - 1]) && IsTokenBoundary(data, at + 4))
                count++;
            index = at + 4;
        }
    }

    public static bool ContainsPdfName(ReadOnlySpan<byte> data, ReadOnlySpan<byte> name)
    {
        var index = 0;
        while (true)
        {
            var at = IndexOf(data, name, index);
            if (at < 0)
                return false;
            var beforeOk = at == 0 || IsDelimiter(data[at - 1]) || PdfWhitespace.Contains(data[at - 1]);
            var after = at + name.Length;
            var afterOk = after >= data.Length || IsDelimiter(data[after]) || PdfWhitespace.Contains(data[after]);
            if (beforeOk && afterOk)
                return true;
            index = at + 1;
        }
    }

    public static bool ContainsAnyPdfName(ReadOnlySpan<byte> data, ReadOnlySpan<byte> first, ReadOnlySpan<byte> second, ReadOnlySpan<byte> third)
        => ContainsPdfName(data, first) || ContainsPdfName(data, second) || ContainsPdfName(data, third);

    public static int SkipEol(ReadOnlySpan<byte> data, int index)
    {
        if (index < data.Length && data[index] == (byte)'\r')
            index++;
        if (index < data.Length && data[index] == (byte)'\n')
            index++;
        return index;
    }

    public static ReadOnlySpan<byte> StreamHeaderWindow(ReadOnlySpan<byte> data, int streamKeyword, int maxLookbehind = 512)
    {
        var start = Math.Max(0, streamKeyword - maxLookbehind);
        return data.Slice(start, streamKeyword - start);
    }

    public static bool HeaderContains(ReadOnlySpan<byte> header, ReadOnlySpan<byte> token)
        => header.IndexOf(token) >= 0;

    public static string Ascii(ReadOnlySpan<byte> data)
        => Encoding.ASCII.GetString(data);

    private static bool IsDigit(byte value) => value is >= (byte)'0' and <= (byte)'9';

    private static bool IsDelimiter(byte value) => PdfDelimiters.Contains(value);

    private static bool IsTokenBoundary(ReadOnlySpan<byte> data, int index)
        => index >= data.Length || PdfWhitespace.Contains(data[index]) || PdfDelimiters.Contains(data[index]);
}
