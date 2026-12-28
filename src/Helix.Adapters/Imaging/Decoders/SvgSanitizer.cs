using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Helix;
using Helix.Adapters.Contracts;

namespace Helix.Adapters.Imaging.Decoders;

/// <summary>Removes active content, external references, and unsafe CSS from SVG markup.</summary>
internal static class SvgSanitizer
{
    private static readonly FrozenSet<string> RemovedElements = new[]
    {
        "script", "foreignObject", "iframe", "embed", "object", "audio", "video",
        "handler", "listener", "prefetch", "animate", "animateTransform", "animateMotion",
        "set", "animation", "discard"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> UriAttributes = new[]
    {
        "href", "xlink:href", "src", "poster"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex CssUrl = new(@"url\s*\(\s*(['""]?)(.*?)\1\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex CssComments = new(@"/\*.*?\*/", RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex UnsafeCss = new(@"(@import|expression\s*\(|javascript:|behavior\s*:|-moz-binding|vbscript:)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static byte[] Sanitize(ReadOnlySpan<byte> data, SecurityBudget budget, int depth)
    {
        budget.CheckDepth(depth);
        XDocument document;
        try
        {
            using var stream = new MemoryStream(data.ToArray(), writable: false);
            using var reader = XmlReader.Create(stream, SvgViewport.SafeSettings());
            document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException ex)
        {
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "SVG markup could not be parsed.", ex);
        }

        if (document.Root is null || !document.Root.Name.LocalName.Equals("svg", StringComparison.OrdinalIgnoreCase))
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "SVG root element is missing.");

        SanitizeElement(document.Root, budget, depth);
        using var output = new MemoryStream();
        using (var writer = XmlWriter.Create(output, new XmlWriterSettings { Encoding = new UTF8Encoding(false), OmitXmlDeclaration = false }))
            document.Save(writer);
        return output.ToArray();
    }

    private static void SanitizeElement(XElement element, SecurityBudget budget, int depth)
    {
        foreach (var child in element.Elements().ToList())
        {
            if (RemovedElements.Contains(child.Name.LocalName))
            {
                child.Remove();
                continue;
            }
            SanitizeElement(child, budget, depth);
        }

        foreach (var attribute in element.Attributes().ToList())
        {
            var name = attribute.Name.LocalName;
            if (name.StartsWith("on", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("onload", StringComparison.OrdinalIgnoreCase))
            {
                attribute.Remove();
                continue;
            }

            if (UriAttributes.Contains(name) || UriAttributes.Contains(attribute.Name.ToString()))
            {
                if (!IsSafeUri(attribute.Value, element.Name.LocalName, budget, depth))
                {
                    attribute.Remove();
                    continue;
                }
                if (TryDecodeDataUri(attribute.Value, out var payload, out var mediaType)
                    && mediaType.Contains("svg", StringComparison.OrdinalIgnoreCase))
                {
                    var clean = Sanitize(payload, budget, depth + 1);
                    attribute.Value = "data:image/svg+xml;base64," + Convert.ToBase64String(clean);
                }
                continue;
            }

            if (name.Equals("base", StringComparison.OrdinalIgnoreCase))
            {
                attribute.Remove();
                continue;
            }

            if (name.Equals("style", StringComparison.OrdinalIgnoreCase)
                || attribute.Value.Contains("url", StringComparison.OrdinalIgnoreCase)
                || attribute.Value.Contains("javascript:", StringComparison.OrdinalIgnoreCase))
                attribute.Value = SanitizeCss(attribute.Value);
        }

        if (element.Name.LocalName.Equals("style", StringComparison.OrdinalIgnoreCase))
            element.Value = SanitizeCss(element.Value);
    }

    private static bool IsSafeUri(string value, string element, SecurityBudget budget, int depth)
    {
        var href = value.Trim();
        if (href.Length == 0) return false;
        if (href.StartsWith('#')) return true;
        if (href.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            if (!element.Equals("image", StringComparison.OrdinalIgnoreCase) &&
                !element.Equals("feImage", StringComparison.OrdinalIgnoreCase))
                return false;
            return ValidateDataImage(href, budget, depth);
        }
        return false;
    }

    private static bool ValidateDataImage(string href, SecurityBudget budget, int depth)
    {
        if (!TryDecodeDataUri(href, out var payload, out var mediaType))
            return false;
        if (mediaType.Contains("svg", StringComparison.OrdinalIgnoreCase))
        {
            budget.CheckDepth(depth + 1);
            var header = HeaderInspector.InspectSvg(payload);
            budget.CheckImage(header.Width, header.Height);
            return true;
        }

        var format = FormatSignatures.Detect(payload);
        if (format is DetectedFormat.Unknown or DetectedFormat.Svg)
            return false;
        var image = HeaderInspector.Inspect(format, payload);
        budget.CheckImage(image.Width, image.Height);
        budget.AddEntries();
        return true;
    }

    public static bool TryDecodeDataUri(string href, out byte[] payload, out string mediaType)
    {
        payload = [];
        mediaType = "";
        if (!href.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return false;
        var comma = href.IndexOf(',');
        if (comma < 0) return false;
        var header = href[5..comma];
        var body = href[(comma + 1)..];
        var parts = header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        mediaType = parts.Length > 0 && parts[0].Contains('/') ? parts[0] : "text/plain";
        var base64 = parts.Any(p => p.Equals("base64", StringComparison.OrdinalIgnoreCase));
        try
        {
            payload = base64 ? Convert.FromBase64String(body) : Encoding.UTF8.GetBytes(Uri.UnescapeDataString(body));
            return payload.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string SanitizeCss(string css)
    {
        if (string.IsNullOrWhiteSpace(css)) return "";
        // Escaped CSS can disguise external references; discard declarations that use escapes.
        if (css.Contains('\\'))
            return "";
        css = CssComments.Replace(css, "");
        if (UnsafeCss.IsMatch(css))
            return "";
        return CssUrl.Replace(css, match =>
        {
            var target = match.Groups[2].Value.Trim();
            return target.StartsWith('#') ? match.Value : "none";
        });
    }
}
