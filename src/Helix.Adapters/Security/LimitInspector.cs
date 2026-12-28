using System.IO.Compression;
using Helix;
using Helix.Adapters.Contracts;

namespace Helix.Adapters.Security;

/// <summary>Streaming ZIP and PDF limit inspection against a shared invocation budget.</summary>
public static class LimitInspector
{
    private const int BufferSize = 81920;
    private const int NestedProbeLimit = 8 * 1024 * 1024;

    public static byte[] ReadBounded(Stream stream, SecurityBudget budget, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(budget);
        using var output = new MemoryStream();
        var chunk = new byte[BufferSize];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = stream.Read(chunk, 0, chunk.Length);
            if (read == 0)
                break;
            budget.CheckInput(output.Length + read);
            output.Write(chunk, 0, read);
        }
        return output.ToArray();
    }

    public static void InspectZip(byte[] bytes, SecurityBudget budget, int depth = 0, bool account = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentNullException.ThrowIfNull(budget);
        budget.CheckInput(bytes.LongLength);
        budget.CheckDepth(depth);

        try
        {
            using var input = new MemoryStream(bytes, writable: false);
            using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: false);
            if (archive.Entries.Count > budget.Limits.MaxEntryCount)
                Reject($"Archive entry count exceeds the limit of {budget.Limits.MaxEntryCount}.");
            if (account)
                budget.AddEntries(archive.Entries.Count);

            long localUncompressed = 0;
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsDirectory(entry))
                    continue;

                var compressed = Math.Max(0, entry.CompressedLength);
                var declared = Math.Max(0, entry.Length);
                if (declared > budget.Limits.MaxUncompressedBytes)
                    Reject($"Uncompressed entry '{entry.FullName}' exceeds the configured size limit.");
                budget.CheckRatio(compressed, declared);

                using var entryStream = entry.Open();
                var remaining = account
                    ? budget.Limits.MaxUncompressedBytes - budget.UncompressedBytes
                    : budget.Limits.MaxUncompressedBytes - localUncompressed;
                var measured = MeasureInflated(entryStream, remaining, entry.FullName, cancellationToken);
                localUncompressed += measured;
                if (localUncompressed > budget.Limits.MaxUncompressedBytes)
                    Reject("Total uncompressed size exceeds the configured limit.");
                budget.CheckRatio(compressed, measured);
                if (account)
                    budget.AddUncompressed(measured);

                if (measured > 0 && measured <= NestedProbeLimit)
                {
                    var nested = ReadEntry(entry, measured, cancellationToken);
                    if (ByteScan.IsZip(nested))
                        InspectZip(nested, budget, depth + 1, account, cancellationToken);
                    else if (ByteScan.IsPdf(nested))
                        InspectPdf(nested, budget, depth + 1, account, cancellationToken);
                }
            }
        }
        catch (HelixException)
        {
            throw;
        }
        catch (InvalidDataException ex)
        {
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "ZIP container is malformed.", ex);
        }
        catch (IOException ex)
        {
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "ZIP container could not be read.", ex);
        }
    }

    public static void InspectPdf(byte[] bytes, SecurityBudget budget, int depth = 0, bool account = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentNullException.ThrowIfNull(budget);
        budget.CheckInput(bytes.LongLength);
        budget.CheckDepth(depth);

        var data = bytes.AsSpan();
        if (!ByteScan.IsPdf(data))
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "Input is not a PDF document.");

        var objectCount = ByteScan.CountPdfObjects(data);
        if (objectCount > budget.Limits.MaxEntryCount)
            Reject($"PDF object count exceeds the limit of {budget.Limits.MaxEntryCount}.");
        if (account)
            budget.AddEntries(Math.Max(1, objectCount));

        long localDecoded = 0;
        var embeddedFiles = 0;
        var index = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var streamAt = FindStreamKeyword(data, index);
            if (streamAt < 0)
                break;

            var header = ByteScan.StreamHeaderWindow(data, streamAt);
            var dataStart = ByteScan.SkipEol(data, streamAt + 6);
            var endAt = ByteScan.IndexOf(data, "endstream"u8, dataStart);
            if (endAt < 0)
                throw new HelixException(HelixErrorKind.ContentDisarmRejection, "PDF stream is missing an endstream marker.");

            var payloadLength = Math.Max(0, endAt - dataStart);
            while (payloadLength > 0 && (data[dataStart + payloadLength - 1] == (byte)'\n' || data[dataStart + payloadLength - 1] == (byte)'\r'))
                payloadLength--;

            var remaining = account
                ? budget.Limits.MaxUncompressedBytes - budget.UncompressedBytes
                : budget.Limits.MaxUncompressedBytes - localDecoded;
            long decoded = payloadLength;
            if (IsFlate(header))
                decoded = MeasureFlate(bytes, dataStart, payloadLength, remaining, cancellationToken);

            localDecoded += decoded;
            if (localDecoded > budget.Limits.MaxUncompressedBytes)
                Reject("Total decoded PDF stream size exceeds the configured limit.");
            budget.CheckRatio(payloadLength, decoded);
            if (account)
                budget.AddUncompressed(decoded);

            if (ByteScan.HeaderContains(header, "/EmbeddedFile"u8) || ByteScan.HeaderContains(header, "/Filespec"u8))
            {
                embeddedFiles++;
                budget.CheckDepth(depth + 1);
                if (embeddedFiles > budget.Limits.MaxEntryCount)
                    Reject("PDF embedded-file count exceeds the configured limit.");
            }

            if (decoded > 0 && decoded <= NestedProbeLimit && payloadLength > 0)
            {
                // Nested containers are inspected from the decoded payload when the stream inflates as a ZIP or PDF.
                if (IsFlate(header))
                {
                    var nested = InflatePrefix(bytes, dataStart, payloadLength, (int)Math.Min(decoded, NestedProbeLimit), cancellationToken);
                    if (ByteScan.IsZip(nested))
                        InspectZip(nested, budget, depth + 1, account, cancellationToken);
                    else if (ByteScan.IsPdf(nested))
                        InspectPdf(nested, budget, depth + 1, account, cancellationToken);
                }
            }

            index = endAt + 9;
        }
    }

    internal static long MeasureInflated(Stream stream, long remaining, string name, CancellationToken cancellationToken)
    {
        if (remaining < 0)
            Reject("Total uncompressed size exceeds the configured limit.");

        var buffer = new byte[BufferSize];
        long total = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read == 0)
                return total;
            total += read;
            if (total > remaining)
                Reject($"Uncompressed size of '{name}' exceeds the configured limit.");
        }
    }

    private static long MeasureFlate(byte[] bytes, int start, int length, long remaining, CancellationToken cancellationToken)
    {
        if (length <= 0)
            return 0;
        if (TryMeasureCompressed(bytes, start, length, remaining, zlib: true, cancellationToken, out var zlib))
            return zlib;
        if (TryMeasureCompressed(bytes, start, length, remaining, zlib: false, cancellationToken, out var deflate))
            return deflate;
        throw new HelixException(HelixErrorKind.ContentDisarmRejection, "PDF Flate stream could not be decoded.");
    }

    private static bool TryMeasureCompressed(
        byte[] bytes, int start, int length, long remaining, bool zlib, CancellationToken cancellationToken, out long decoded)
    {
        decoded = 0;
        try
        {
            using var slice = new MemoryStream(bytes, start, length, writable: false);
            using Stream inflater = zlib
                ? new ZLibStream(slice, CompressionMode.Decompress)
                : new DeflateStream(slice, CompressionMode.Decompress);
            decoded = MeasureInflated(inflater, remaining, "pdf-stream", cancellationToken);
            return true;
        }
        catch (HelixException)
        {
            throw;
        }
        catch (InvalidDataException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static byte[] InflatePrefix(byte[] bytes, int start, int length, int maxBytes, CancellationToken cancellationToken)
    {
        try
        {
            using var slice = new MemoryStream(bytes, start, length, writable: false);
            using var zlib = new ZLibStream(slice, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[BufferSize];
            while (output.Length < maxBytes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = zlib.Read(buffer, 0, (int)Math.Min(buffer.Length, maxBytes - output.Length));
                if (read == 0)
                    break;
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }
        catch (InvalidDataException)
        {
            return [];
        }
        catch (IOException)
        {
            return [];
        }
    }

    private static int FindStreamKeyword(ReadOnlySpan<byte> data, int start)
    {
        var index = start;
        while (true)
        {
            var at = ByteScan.IndexOf(data, "stream"u8, index);
            if (at < 0)
                return -1;
            var after = at + 6;
            var keyword = (at == 0 || IsPdfSpace(data[at - 1]) || data[at - 1] == (byte)'>')
                && after < data.Length
                && (data[after] == (byte)'\n' || data[after] == (byte)'\r');
            if (keyword)
                return at;
            index = at + 6;
        }
    }

    private static bool IsFlate(ReadOnlySpan<byte> header)
        => ByteScan.HeaderContains(header, "/FlateDecode"u8) || ByteScan.HeaderContains(header, "/Fl"u8);

    private static bool IsDirectory(ZipArchiveEntry entry)
        => string.IsNullOrEmpty(entry.Name) && entry.FullName.EndsWith('/');

    private static byte[] ReadEntry(ZipArchiveEntry entry, long measured, CancellationToken cancellationToken)
    {
        using var nestedInput = entry.Open();
        using var nestedBuffer = new MemoryStream(measured > 0 && measured <= int.MaxValue ? (int)measured : 0);
        var buffer = new byte[BufferSize];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = nestedInput.Read(buffer, 0, buffer.Length);
            if (read == 0)
                break;
            nestedBuffer.Write(buffer, 0, read);
        }
        return nestedBuffer.ToArray();
    }

    private static bool IsPdfSpace(byte value) => value is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'\f' or 0;

    private static void Reject(string message) =>
        throw new HelixException(HelixErrorKind.ZipBombRejection, message);
}
