using Helix;
using Helix.Adapters.Contracts;

namespace Helix.Adapters.Imaging.Decoders;

internal readonly record struct ImageHeader(int Width, int Height, int PageCount);

/// <summary>Reads image dimensions from container headers before any pixel allocation.</summary>
internal static class HeaderInspector
{
    private static readonly Func<ReadOnlySpan<byte>, ImageHeader>[] Inspectors =
    [
        _ => throw new HelixException(HelixErrorKind.UnsupportedFormat, "Image format is not recognized."),
        InspectJpeg,
        InspectPng,
        InspectTiff,
        InspectSvg
    ];

    public static ImageHeader Inspect(DetectedFormat format, ReadOnlySpan<byte> data) =>
        Inspectors[(int)format](data);

    public static ImageHeader InspectJpeg(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "JPEG header is invalid.");

        var i = 2;
        while (i + 3 < data.Length)
        {
            if (data[i] != 0xFF)
            {
                i++;
                continue;
            }
            while (i < data.Length && data[i] == 0xFF) i++;
            if (i >= data.Length) break;
            var marker = data[i++];
            if (marker is 0xD8 or 0xD9 or 0x01 || marker is >= 0xD0 and <= 0xD7)
                continue;
            if (i + 1 >= data.Length) break;
            var length = (data[i] << 8) | data[i + 1];
            if (length < 2 || i + length > data.Length)
                throw new HelixException(HelixErrorKind.UnsupportedFormat, "JPEG segment length is invalid.");
            if (IsStartOfFrame(marker))
            {
                if (length < 7)
                    throw new HelixException(HelixErrorKind.UnsupportedFormat, "JPEG start-of-frame segment is truncated.");
                var height = (data[i + 3] << 8) | data[i + 4];
                var width = (data[i + 5] << 8) | data[i + 6];
                if (width <= 0 || height <= 0)
                    throw new HelixException(HelixErrorKind.ContentDisarmRejection, "JPEG dimensions are invalid.");
                return new ImageHeader(width, height, 1);
            }
            i += length;
        }

        throw new HelixException(HelixErrorKind.UnsupportedFormat, "JPEG start-of-frame marker was not found.");
    }

    public static ImageHeader InspectPng(ReadOnlySpan<byte> data)
    {
        if (data.Length < 24)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "PNG header is truncated.");
        if (data[12] != (byte)'I' || data[13] != (byte)'H' || data[14] != (byte)'D' || data[15] != (byte)'R')
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "PNG IHDR chunk is missing.");
        var width = ReadBigEndian32(data, 16);
        var height = ReadBigEndian32(data, 20);
        if (width <= 0 || height <= 0)
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "PNG dimensions are invalid.");
        return new ImageHeader(width, height, 1);
    }

    public static ImageHeader InspectTiff(ReadOnlySpan<byte> data)
    {
        var pages = TiffDirectory.ReadPages(data);
        if (pages.Count == 0)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "TIFF contains no full-resolution pages.");
        return new ImageHeader(pages[0].Width, pages[0].Height, pages.Count);
    }

    public static ImageHeader InspectSvg(ReadOnlySpan<byte> data)
    {
        var (width, height) = SvgViewport.Read(data);
        return new ImageHeader(width, height, 1);
    }

    private static bool IsStartOfFrame(byte marker) =>
        marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF;

    private static int ReadBigEndian32(ReadOnlySpan<byte> data, int offset) =>
        (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];
}

internal readonly record struct TiffPageHeader(int Directory, int Width, int Height, int Compression, int Orientation, bool Reduced);

internal static class TiffDirectory
{
    private static readonly HashSet<int> SupportedCompressions =
    [
        1,     // NONE
        2,     // CCITT RLE
        3,     // CCITT Group 3
        4,     // CCITT Group 4
        5,     // LZW
        7,     // JPEG
        8,     // Deflate
        32773, // PackBits
        32946  // Adobe Deflate
    ];

    public static IReadOnlyList<TiffPageHeader> ReadPages(ReadOnlySpan<byte> data)
    {
        if (!FormatSignatures.IsTiff(data) || data.Length < 8)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "TIFF header is invalid.");

        var little = data[0] == (byte)'I';
        var magic = ReadU16(data, 2, little);
        var pages = new List<TiffPageHeader>();
        if (magic == 43)
            ReadBigTiff(data, little, pages);
        else
            ReadClassic(data, little, pages);
        return pages;
    }

    public static void EnsureSupported(TiffPageHeader page)
    {
        if (!SupportedCompressions.Contains(page.Compression))
            throw new HelixException(HelixErrorKind.UnsupportedFormat,
                $"TIFF compression {page.Compression} is not supported.");
        if (page.Width <= 0 || page.Height <= 0)
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "TIFF dimensions are invalid.");
    }

    private static void ReadClassic(ReadOnlySpan<byte> data, bool little, List<TiffPageHeader> pages)
    {
        var offset = ReadU32(data, 4, little);
        var seen = new HashSet<uint>();
        var directory = 0;
        while (offset != 0)
        {
            if (!seen.Add(offset) || offset + 2 > (uint)data.Length)
                throw new HelixException(HelixErrorKind.UnsupportedFormat, "TIFF directory chain is invalid.");
            var count = ReadU16(data, (int)offset, little);
            var entries = (int)offset + 2;
            if (entries + count * 12 + 4 > data.Length)
                throw new HelixException(HelixErrorKind.UnsupportedFormat, "TIFF directory is truncated.");
            AddPage(data, little, entries, count, 12, directory, pages);
            offset = ReadU32(data, entries + count * 12, little);
            directory++;
            if (directory > 10_000)
                throw new HelixException(HelixErrorKind.ZipBombRejection, "TIFF directory count exceeds the supported limit.");
        }
    }

    private static void ReadBigTiff(ReadOnlySpan<byte> data, bool little, List<TiffPageHeader> pages)
    {
        if (data.Length < 16)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "BigTIFF header is truncated.");
        var offset = ReadU64(data, 8, little);
        var seen = new HashSet<ulong>();
        var directory = 0;
        while (offset != 0)
        {
            if (!seen.Add(offset) || offset + 8 > (ulong)data.Length)
                throw new HelixException(HelixErrorKind.UnsupportedFormat, "BigTIFF directory chain is invalid.");
            var count = (int)ReadU64(data, (int)offset, little);
            var entries = (int)offset + 8;
            if (count < 0 || entries + count * 20L + 8 > data.Length)
                throw new HelixException(HelixErrorKind.UnsupportedFormat, "BigTIFF directory is truncated.");
            AddPage(data, little, entries, count, 20, directory, pages);
            offset = ReadU64(data, entries + count * 20, little);
            directory++;
            if (directory > 10_000)
                throw new HelixException(HelixErrorKind.ZipBombRejection, "TIFF directory count exceeds the supported limit.");
        }
    }

    private static void AddPage(
        ReadOnlySpan<byte> data, bool little, int entries, int count, int entrySize, int directory, List<TiffPageHeader> pages)
    {
        var width = 0;
        var height = 0;
        var compression = 1;
        var orientation = 1;
        var subfile = 0;
        for (var i = 0; i < count; i++)
        {
            var entry = entries + i * entrySize;
            var tag = ReadU16(data, entry, little);
            var type = ReadU16(data, entry + 2, little);
            var valueOffset = entry + (entrySize == 12 ? 8 : 12);
            var value = ReadTagValue(data, little, type, valueOffset, entrySize == 20);
            switch (tag)
            {
                case 256: width = value; break;
                case 257: height = value; break;
                case 259: compression = value; break;
                case 274: orientation = value; break;
                case 254: subfile = value; break;
            }
        }

        var reduced = (subfile & 1) != 0;
        if (reduced) return;
        var page = new TiffPageHeader(directory, width, height, compression, orientation is >= 1 and <= 8 ? orientation : 1, false);
        EnsureSupported(page);
        pages.Add(page);
    }

    private static int ReadTagValue(ReadOnlySpan<byte> data, bool little, int type, int offset, bool bigTiff)
    {
        return type switch
        {
            3 => ReadU16(data, offset, little),
            4 => (int)ReadU32(data, offset, little),
            16 => (int)ReadU64(data, offset, little),
            1 or 2 or 6 or 7 => data[offset],
            _ => bigTiff ? (int)ReadU64(data, offset, little) : (int)ReadU32(data, offset, little)
        };
    }

    private static ushort ReadU16(ReadOnlySpan<byte> data, int offset, bool little)
    {
        if ((uint)offset + 2 > (uint)data.Length)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "TIFF field is truncated.");
        return little
            ? (ushort)(data[offset] | (data[offset + 1] << 8))
            : (ushort)((data[offset] << 8) | data[offset + 1]);
    }

    private static uint ReadU32(ReadOnlySpan<byte> data, int offset, bool little)
    {
        if ((uint)offset + 4 > (uint)data.Length)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "TIFF field is truncated.");
        return little
            ? (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24))
            : (uint)((data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3]);
    }

    private static ulong ReadU64(ReadOnlySpan<byte> data, int offset, bool little)
    {
        var lo = ReadU32(data, little ? offset : offset + 4, little);
        var hi = ReadU32(data, little ? offset + 4 : offset, little);
        return little ? lo | ((ulong)hi << 32) : hi | ((ulong)lo << 32);
    }
}
