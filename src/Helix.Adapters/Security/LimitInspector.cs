using System.IO.Compression;

namespace Helix.Adapters.Security;

public static class LimitInspector
{
    public static byte[] ReadBounded(Stream stream, LimitSettings limits)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        long total = 0;
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            total += read;
            if (total > limits.MaxCompressedBytes)
            {
                throw new AdapterException(AdapterFailureKind.ZipBomb,
                    $"Compressed size exceeds the configured limit of {limits.MaxCompressedBytes} bytes.");
            }
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    public static void InspectZip(byte[] bytes, LimitSettings limits, int depth = 0)
    {
        if (depth > limits.MaxNestingDepth)
        {
            throw new AdapterException(AdapterFailureKind.ZipBomb,
                $"Archive nesting depth exceeds the configured limit of {limits.MaxNestingDepth}.");
        }

        using var input = new MemoryStream(bytes, writable: false);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: false);
        if (archive.Entries.Count > limits.MaxEntryCount)
        {
            throw new AdapterException(AdapterFailureKind.ZipBomb,
                $"Archive entry count exceeds the configured limit of {limits.MaxEntryCount}.");
        }

        long uncompressedTotal = 0;
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name) && entry.FullName.EndsWith('/'))
            {
                continue;
            }

            var compressed = entry.CompressedLength;
            var declared = entry.Length;
            if (declared > limits.MaxUncompressedBytes)
            {
                throw new AdapterException(AdapterFailureKind.ZipBomb,
                    $"Uncompressed entry '{entry.FullName}' exceeds the configured size limit.");
            }

            if (compressed > 0 && declared / (double)compressed > limits.MaxExpansionRatio)
            {
                throw new AdapterException(AdapterFailureKind.ZipBomb,
                    $"Expansion ratio for '{entry.FullName}' exceeds the configured limit of {limits.MaxExpansionRatio}.");
            }

            using var entryStream = entry.Open();
            var measured = MeasureInflated(entryStream, limits.MaxUncompressedBytes - uncompressedTotal, entry.FullName);
            uncompressedTotal += measured;
            if (uncompressedTotal > limits.MaxUncompressedBytes)
            {
                throw new AdapterException(AdapterFailureKind.ZipBomb,
                    "Total uncompressed size exceeds the configured limit.");
            }

            if (compressed > 0 && measured / (double)Math.Max(1, compressed) > limits.MaxExpansionRatio)
            {
                throw new AdapterException(AdapterFailureKind.ZipBomb,
                    $"Measured expansion ratio for '{entry.FullName}' exceeds the configured limit.");
            }

            if (LooksLikeZip(entry.FullName) && measured > 0 && measured <= 8 * 1024 * 1024)
            {
                using var nestedInput = entry.Open();
                using var nestedBuffer = new MemoryStream();
                nestedInput.CopyTo(nestedBuffer);
                var nested = nestedBuffer.ToArray();
                if (nested.Length >= 4 && nested[0] == (byte)'P' && nested[1] == (byte)'K')
                {
                    InspectZip(nested, limits, depth + 1);
                }
            }
        }
    }

    public static void InspectPdf(byte[] bytes, LimitSettings limits)
    {
        if (bytes.LongLength > limits.MaxCompressedBytes)
        {
            throw new AdapterException(AdapterFailureKind.ZipBomb,
                $"PDF size exceeds the configured limit of {limits.MaxCompressedBytes} bytes.");
        }

        var text = System.Text.Encoding.Latin1.GetString(bytes);
        var objectCount = CountOccurrences(text, " obj");
        if (objectCount > limits.MaxEntryCount)
        {
            throw new AdapterException(AdapterFailureKind.ZipBomb,
                $"PDF object count exceeds the configured limit of {limits.MaxEntryCount}.");
        }

        long decodedTotal = 0;
        var index = 0;
        var depth = 0;
        while (true)
        {
            var streamAt = text.IndexOf("stream", index, StringComparison.Ordinal);
            if (streamAt < 0)
            {
                break;
            }

            var headerStart = Math.Max(0, streamAt - 400);
            var header = text.Substring(headerStart, streamAt - headerStart);
            var dataStart = streamAt + 6;
            if (dataStart < bytes.Length && bytes[dataStart] == (byte)'\r') dataStart++;
            if (dataStart < bytes.Length && bytes[dataStart] == (byte)'\n') dataStart++;
            var endAt = text.IndexOf("endstream", dataStart, StringComparison.Ordinal);
            if (endAt < 0)
            {
                break;
            }

            var payloadLength = Math.Max(0, endAt - dataStart);
            long decoded = payloadLength;
            if (header.Contains("/FlateDecode", StringComparison.Ordinal) || header.Contains("/Fl ", StringComparison.Ordinal))
            {
                decoded = MeasureFlate(bytes, dataStart, payloadLength, limits.MaxUncompressedBytes - decodedTotal);
            }

            decodedTotal += decoded;
            if (decodedTotal > limits.MaxUncompressedBytes)
            {
                throw new AdapterException(AdapterFailureKind.ZipBomb,
                    "Total decoded PDF stream size exceeds the configured limit.");
            }

            if (payloadLength > 0 && decoded / (double)payloadLength > limits.MaxExpansionRatio)
            {
                throw new AdapterException(AdapterFailureKind.ZipBomb,
                    "A PDF stream expansion ratio exceeds the configured limit.");
            }

            if (header.Contains("/EmbeddedFile", StringComparison.Ordinal) || header.Contains("/Filespec", StringComparison.Ordinal))
            {
                depth++;
                if (depth > limits.MaxNestingDepth)
                {
                    throw new AdapterException(AdapterFailureKind.ZipBomb,
                        "PDF embedded-file nesting exceeds the configured limit.");
                }
            }

            index = endAt + 9;
        }
    }

    private static long MeasureInflated(Stream stream, long remaining, string name)
    {
        if (remaining < 0)
        {
            throw new AdapterException(AdapterFailureKind.ZipBomb, "Total uncompressed size exceeds the configured limit.");
        }

        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > remaining)
            {
                throw new AdapterException(AdapterFailureKind.ZipBomb,
                    $"Uncompressed size of '{name}' exceeds the configured limit.");
            }
        }
        return total;
    }

    private static long MeasureFlate(byte[] bytes, int start, int length, long remaining)
    {
        if (length <= 0)
        {
            return 0;
        }

        try
        {
            using var slice = new MemoryStream(bytes, start, length, writable: false);
            using var zlib = new ZLibStream(slice, CompressionMode.Decompress);
            return MeasureInflated(zlib, remaining, "pdf-stream");
        }
        catch (AdapterException)
        {
            throw;
        }
        catch (Exception)
        {
            try
            {
                using var slice = new MemoryStream(bytes, start, length, writable: false);
                using var deflate = new DeflateStream(slice, CompressionMode.Decompress);
                return MeasureInflated(deflate, remaining, "pdf-stream");
            }
            catch (AdapterException)
            {
                throw;
            }
            catch (Exception)
            {
                return length;
            }
        }
    }

    private static bool LooksLikeZip(string name)
    {
        var lower = name.ToLowerInvariant();
        return lower.EndsWith(".zip") || lower.EndsWith(".docx") || lower.EndsWith(".docm") || lower.EndsWith(".xlsx");
    }

    private static int CountOccurrences(string text, string token)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += token.Length;
        }
        return count;
    }
}
