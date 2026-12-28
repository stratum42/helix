using System.Collections.Frozen;

namespace Helix.Adapters.Sources;

internal static class ImageHeaders
{
    private delegate bool TryReadSize(ReadOnlySpan<byte> data, out int width, out int height);

    private static readonly (ReadOnlyMemory<byte> Magic, string MediaType, TryReadSize Reader)[] Formats =
    [
        (new byte[] { 0x89, 0x50, 0x4E, 0x47 }, "image/png", TryPng),
        (new byte[] { 0xFF, 0xD8, 0xFF }, "image/jpeg", TryJpeg),
        ("GIF8"u8.ToArray(), "image/gif", TryGif),
        ("BM"u8.ToArray(), "image/bmp", TryBmp),
        ("RIFF"u8.ToArray(), "image/webp", TryWebp)
    ];

    private static readonly FrozenDictionary<string, string> MediaTypes = FrozenDictionary.ToFrozenDictionary(
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["image/png"] = "image/png",
            ["image/jpeg"] = "image/jpeg",
            ["image/jpg"] = "image/jpeg",
            ["image/gif"] = "image/gif",
            ["image/bmp"] = "image/bmp",
            ["image/webp"] = "image/webp",
            ["image/tiff"] = "image/tiff",
            ["image/x-emf"] = "image/emf",
            ["image/x-wmf"] = "image/wmf"
        });

    public static ImageContentInfo Read(byte[] data, string? declaredMediaType)
    {
        var mediaType = NormalizeMediaType(declaredMediaType, data);
        if (TryDimensions(data, out var width, out var height))
            return new ImageContentInfo(data, mediaType, width, height);
        return new ImageContentInfo(data, mediaType, 0, 0);
    }

    public static bool TryDimensions(ReadOnlySpan<byte> data, out int width, out int height)
    {
        foreach (var format in Formats)
        {
            if (data.StartsWith(format.Magic.Span) && format.Reader(data, out width, out height))
                return width > 0 && height > 0;
        }

        width = 0;
        height = 0;
        return false;
    }

    private static string NormalizeMediaType(string? declared, ReadOnlySpan<byte> data)
    {
        if (!string.IsNullOrWhiteSpace(declared) && MediaTypes.TryGetValue(declared, out var mapped))
            return mapped;
        foreach (var format in Formats)
        {
            if (data.StartsWith(format.Magic.Span))
                return format.MediaType;
        }
        return string.IsNullOrWhiteSpace(declared) ? "application/octet-stream" : declared;
    }

    private static bool TryPng(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data.Length < 24)
            return false;
        width = ReadInt32BigEndian(data[16..20]);
        height = ReadInt32BigEndian(data[20..24]);
        return true;
    }

    private static bool TryJpeg(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;
        var index = 2;
        while (index + 8 < data.Length)
        {
            if (data[index] != 0xFF)
            {
                index++;
                continue;
            }

            var marker = data[index + 1];
            if (marker is 0xD8 or 0xD9 or 0x01 || marker is >= 0xD0 and <= 0xD7)
            {
                index += 2;
                continue;
            }

            if (index + 3 >= data.Length)
                return false;
            var length = (data[index + 2] << 8) | data[index + 3];
            if (length < 2)
                return false;
            if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
            {
                if (index + 8 >= data.Length)
                    return false;
                height = (data[index + 5] << 8) | data[index + 6];
                width = (data[index + 7] << 8) | data[index + 8];
                return true;
            }

            index += 2 + length;
        }

        return false;
    }

    private static bool TryGif(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data.Length < 10)
            return false;
        width = data[6] | (data[7] << 8);
        height = data[8] | (data[9] << 8);
        return true;
    }

    private static bool TryBmp(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data.Length < 26)
            return false;
        width = BitConverter.ToInt32(data[18..22]);
        height = Math.Abs(BitConverter.ToInt32(data[22..26]));
        return true;
    }

    private static bool TryWebp(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data.Length < 30 || !data[8..12].SequenceEqual("WEBP"u8))
            return false;
        if (data[12..16].SequenceEqual("VP8X"u8) && data.Length >= 30)
        {
            width = 1 + (data[24] | (data[25] << 8) | (data[26] << 16));
            height = 1 + (data[27] | (data[28] << 8) | (data[29] << 16));
            return true;
        }
        if (data[12..16].SequenceEqual("VP8 "u8) && data.Length >= 30)
        {
            width = data[26] | ((data[27] & 0x3F) << 8);
            height = data[28] | ((data[29] & 0x3F) << 8);
            return true;
        }
        if (data[12..16].SequenceEqual("VP8L"u8) && data.Length >= 25)
        {
            var bits = data[21] | (data[22] << 8) | (data[23] << 16) | (data[24] << 24);
            width = (bits & 0x3FFF) + 1;
            height = ((bits >> 14) & 0x3FFF) + 1;
            return true;
        }
        return false;
    }

    private static int ReadInt32BigEndian(ReadOnlySpan<byte> data)
        => (data[0] << 24) | (data[1] << 16) | (data[2] << 8) | data[3];
}

internal readonly record struct ImageContentInfo(byte[] Data, string MediaType, int Width, int Height);
