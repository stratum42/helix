using System.Globalization;
using System.Xml;
using Helix;
using Helix.Adapters.Contracts;

namespace Helix.Adapters.Imaging.Decoders;

internal static class SvgViewport
{
    public static (int Width, int Height) Read(ReadOnlySpan<byte> data)
    {
        using var stream = new MemoryStream(data.ToArray(), writable: false);
        using var reader = XmlReader.Create(stream, SafeSettings());
        try
        {
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (!reader.LocalName.Equals("svg", StringComparison.OrdinalIgnoreCase))
                    throw new HelixException(HelixErrorKind.UnsupportedFormat, "SVG root element is missing.");

                var width = ParseLength(reader.GetAttribute("width"));
                var height = ParseLength(reader.GetAttribute("height"));
                var viewBox = ParseViewBox(reader.GetAttribute("viewBox"));
                if (width <= 0 && viewBox.Width > 0) width = viewBox.Width;
                if (height <= 0 && viewBox.Height > 0) height = viewBox.Height;
                if (width <= 0) width = 300;
                if (height <= 0) height = 150;
                return (Math.Max(1, (int)Math.Ceiling(width)), Math.Max(1, (int)Math.Ceiling(height)));
            }
        }
        catch (XmlException ex)
        {
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "SVG markup is not well-formed.", ex);
        }

        throw new HelixException(HelixErrorKind.UnsupportedFormat, "SVG root element is missing.");
    }

    public static XmlReaderSettings SafeSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = false,
        IgnoreProcessingInstructions = false,
        MaxCharactersFromEntities = 0,
        MaxCharactersInDocument = 32L * 1024 * 1024
    };

    public static double ParseLength(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        value = value.Trim();
        var unit = 1.0;
        if (value.EndsWith("px", StringComparison.OrdinalIgnoreCase)) value = value[..^2];
        else if (value.EndsWith("pt", StringComparison.OrdinalIgnoreCase)) { unit = 96.0 / 72.0; value = value[..^2]; }
        else if (value.EndsWith("pc", StringComparison.OrdinalIgnoreCase)) { unit = 16.0; value = value[..^2]; }
        else if (value.EndsWith("in", StringComparison.OrdinalIgnoreCase)) { unit = 96.0; value = value[..^2]; }
        else if (value.EndsWith("cm", StringComparison.OrdinalIgnoreCase)) { unit = 96.0 / 2.54; value = value[..^2]; }
        else if (value.EndsWith("mm", StringComparison.OrdinalIgnoreCase)) { unit = 96.0 / 25.4; value = value[..^2]; }
        else if (value.EndsWith('%')) return 0;
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
            return 0;
        return number * unit;
    }

    public static (double X, double Y, double Width, double Height) ParseViewBox(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return (0, 0, 0, 0);
        var parts = value.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4) return (0, 0, 0, 0);
        if (!Try(parts[0], out var x) || !Try(parts[1], out var y) || !Try(parts[2], out var w) || !Try(parts[3], out var h))
            return (0, 0, 0, 0);
        return (x, y, w, h);

        static bool Try(string text, out double number) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number);
    }
}
