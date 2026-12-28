using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Runtime;

namespace Helix.Adapters.Sources;

/// <summary>Opens an RFC 5322 email and extracts headers, body text, quotes, and attachment names.</summary>
public static class EmailSource
{
    public static bool LooksLikeEmail(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8)
            return false;
        var sample = Encoding.UTF8.GetString(data[..Math.Min(data.Length, 4096)]);
        var split = sample.IndexOf("\n\n", StringComparison.Ordinal);
        if (split < 0)
            split = sample.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (split < 0)
            return false;
        var headers = sample[..split];
        return headers.Contains("From:", StringComparison.OrdinalIgnoreCase)
            || headers.Contains("Return-Path:", StringComparison.OrdinalIgnoreCase);
    }

    public static IDocumentSource Open(byte[] data, HelixConfiguration config, SecurityBudget budget, ExecutionRuntime runtime, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);
        cancellationToken.ThrowIfCancellationRequested();
        if (!LooksLikeEmail(data))
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "The file is not a readable email message.");
        var pages = EmailParser.Parse(data, cancellationToken);
        return new EmailDocumentSource(pages);
    }
}

internal sealed class EmailDocumentSource(IReadOnlyList<ExtractedPage> pages) : IDocumentSource
{
    public DocumentKind Kind => DocumentKind.Email;
    public string Format => "eml";
    public IReadOnlyList<PageDescriptor> Pages { get; } =
        pages.Select((page, index) => new PageDescriptor(index, page.Number, page.Width, page.Height)).ToArray();

    public SourcePage LoadPage(int index, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if ((uint)index >= (uint)pages.Count)
            throw new HelixException(HelixErrorKind.InternalFailure, $"Page index {index} is out of range.");
        var page = pages[index];
        return new SourcePage(Pages[index], page.Blocks.ToImmutableArray(), RecognitionMode.Native, []);
    }

    public RenderedPage RenderPage(int index, CancellationToken cancellationToken) =>
        throw new HelixException(HelixErrorKind.InternalFailure, "Email pages do not render.");

    public void Dispose()
    {
    }
}

internal static class EmailParser
{
    private static readonly Regex Quote = new(@"^\s*(>|on .+ wrote:)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Forward = new(@"forwarded message|original message", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static IReadOnlyList<ExtractedPage> Parse(byte[] data, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var text = Decode(data);
        var parts = SplitDigest(text);
        var pages = new List<ExtractedPage>();
        for (var i = 0; i < parts.Count; i++)
            pages.Add(ParseMessage(parts[i], i + 1));
        if (pages.Count == 0)
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "The email message could not be read.");
        return pages;
    }

    private static List<string> SplitDigest(string text)
    {
        if (!text.Contains("multipart/digest", StringComparison.OrdinalIgnoreCase))
            return [text];
        var boundary = Boundary(text);
        if (boundary is null)
            return [text];
        return text.Split("--" + boundary, StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Trim())
            .Where(part => part.Contains("From:", StringComparison.OrdinalIgnoreCase) && part.Length > 0 && !part.StartsWith("--", StringComparison.Ordinal))
            .ToList();
    }

    private static ExtractedPage ParseMessage(string text, int number)
    {
        var normalized = text.Replace("\r\n", "\n");
        var split = normalized.IndexOf("\n\n", StringComparison.Ordinal);
        if (split < 0)
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "The email message has no header boundary.");
        var headers = ReadHeaders(normalized[..split]);
        var body = normalized[(split + 2)..];
        var plain = ExtractBody(headers, body);
        var page = new ExtractedPage { Number = number, Width = 612, Height = 792, Recognition = RecognitionMode.Native };
        var y = 36.0;
        void Add(Block block)
        {
            block.Bounds = NativeBlocks.Box(36, y, 540, 18);
            page.Blocks.Add(block);
            y += 22;
        }

        var party = Header(headers, "from");
        var subject = Header(headers, "subject");
        var timestamp = Header(headers, "date");
        foreach (var line in new[] { ("From", party), ("To", Header(headers, "to")), ("Subject", subject), ("Date", timestamp) })
        {
            if (string.IsNullOrWhiteSpace(line.Item2))
                continue;
            Add(NativeBlocks.Create("", "", ElementType.Header, line.Item1 + ": " + line.Item2, BoundingBox.Empty, NativeBlocks.Source("native-email"), page.Blocks.Count + 1));
        }

        foreach (var attachment in Attachments(headers, body))
            Add(NativeBlocks.Create("", "", ElementType.Annotation, attachment, BoundingBox.Empty, NativeBlocks.Source("native-email"), page.Blocks.Count + 1));

        foreach (var message in SplitBody(plain, party, subject, timestamp))
            Add(message);

        return page;
    }

    private static IEnumerable<Block> SplitBody(string body, string party, string subject, string timestamp)
    {
        var role = MessageRole.Email;
        var currentParty = party;
        var lines = new List<string>();
        foreach (var raw in body.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            var nextRole = Forward.IsMatch(line) ? MessageRole.Forwarded : Quote.IsMatch(line) ? MessageRole.Quoted : role;
            if (nextRole != role && (Forward.IsMatch(line) || Quote.IsMatch(line)))
            {
                if (lines.Count > 0)
                {
                    yield return Message(currentParty, timestamp, subject, role, string.Join("\n", lines));
                    lines.Clear();
                }
                role = nextRole;
                currentParty = role == MessageRole.Quoted ? QuotedParty(line, party) : party;
                lines.Add(line);
                continue;
            }
            lines.Add(line);
        }
        if (lines.Count > 0)
            yield return Message(currentParty, timestamp, subject, role, string.Join("\n", lines).Trim());
    }

    private static Block Message(string party, string timestamp, string subject, MessageRole role, string body)
    {
        var text = string.IsNullOrWhiteSpace(party)
            ? body
            : string.IsNullOrWhiteSpace(timestamp) ? party + ": " + body : party + " (" + timestamp + "): " + body;
        var block = NativeBlocks.Create("", "", ElementType.Message, text, BoundingBox.Empty, NativeBlocks.Source("native-email"), 0);
        block.Message = new MessageContent
        {
            Party = party ?? "",
            Timestamp = timestamp ?? "",
            Subject = subject ?? "",
            Role = role,
            Body = body
        };
        return block;
    }

    private static string QuotedParty(string line, string fallback)
    {
        var wrote = line.IndexOf(" wrote:", StringComparison.OrdinalIgnoreCase);
        return wrote > 0 ? line[..wrote].Trim() : fallback;
    }

    private static Dictionary<string, string> ReadHeaders(string block)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? current = null;
        foreach (var raw in block.Split('\n'))
        {
            if (raw.StartsWith(' ') || raw.StartsWith('\t'))
            {
                if (current is not null)
                    headers[current] = headers[current] + " " + raw.Trim();
                continue;
            }
            var colon = raw.IndexOf(':');
            if (colon <= 0)
                continue;
            current = raw[..colon].Trim();
            headers[current] = raw[(colon + 1)..].Trim();
        }
        return headers;
    }

    private static string Header(Dictionary<string, string> headers, string name) =>
        headers.TryGetValue(name, out var value) ? value : "";

    private static string ExtractBody(Dictionary<string, string> headers, string body)
    {
        var type = Header(headers, "content-type");
        if (type.Contains("multipart/", StringComparison.OrdinalIgnoreCase))
        {
            var boundary = Boundary(type) ?? Boundary(body);
            if (boundary is null)
                return body;
            var plain = new StringBuilder();
            foreach (var part in body.Split("--" + boundary, StringSplitOptions.RemoveEmptyEntries))
            {
                var split = part.Replace("\r\n", "\n").IndexOf("\n\n", StringComparison.Ordinal);
                if (split < 0)
                    continue;
                var partHeaders = ReadHeaders(part.Replace("\r\n", "\n")[..split]);
                var partBody = part.Replace("\r\n", "\n")[(split + 2)..];
                var partType = Header(partHeaders, "content-type");
                if (partType.Contains("text/plain", StringComparison.OrdinalIgnoreCase) || partType.Length == 0 && !partType.Contains("multipart/", StringComparison.OrdinalIgnoreCase))
                    plain.AppendLine(DecodePart(partHeaders, partBody));
                else if (partType.Contains("text/html", StringComparison.OrdinalIgnoreCase) && plain.Length == 0)
                    plain.AppendLine(HtmlToText(DecodePart(partHeaders, partBody)));
            }
            return plain.ToString().Trim();
        }
        if (type.Contains("text/html", StringComparison.OrdinalIgnoreCase))
            return HtmlToText(DecodePart(headers, body));
        return DecodePart(headers, body);
    }

    private static IEnumerable<string> Attachments(Dictionary<string, string> headers, string body)
    {
        var boundary = Boundary(Header(headers, "content-type")) ?? Boundary(body);
        if (boundary is null)
            yield break;
        foreach (var part in body.Split("--" + boundary, StringSplitOptions.RemoveEmptyEntries))
        {
            var disposition = part;
            var marker = disposition.IndexOf("filename=", StringComparison.OrdinalIgnoreCase);
            if (marker < 0)
                continue;
            var name = disposition[(marker + 9)..].Split('\n', ';')[0].Trim().Trim('"');
            if (name.Length > 0)
                yield return name;
        }
    }

    private static string? Boundary(string text)
    {
        var marker = text.IndexOf("boundary=", StringComparison.OrdinalIgnoreCase);
        if (marker < 0)
            return null;
        var value = text[(marker + 9)..].Split(';', '\n', '\r')[0].Trim().Trim('"');
        return value.Length == 0 ? null : value;
    }

    private static string DecodePart(Dictionary<string, string> headers, string body)
    {
        var encoding = Header(headers, "content-transfer-encoding");
        if (encoding.Equals("base64", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return Encoding.UTF8.GetString(Convert.FromBase64String(Regex.Replace(body, @"\s+", "")));
            }
            catch (FormatException)
            {
                throw new HelixException(HelixErrorKind.ContentDisarmRejection, "An email part is not valid base64.");
            }
        }
        if (encoding.Equals("quoted-printable", StringComparison.OrdinalIgnoreCase))
            return DecodeQuotedPrintable(body);
        return body.Trim();
    }

    private static string DecodeQuotedPrintable(string body)
    {
        var bytes = new List<byte>();
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] == '=' && i + 2 < body.Length && Uri.IsHexDigit(body[i + 1]) && Uri.IsHexDigit(body[i + 2]))
            {
                bytes.Add(Convert.ToByte(body.Substring(i + 1, 2), 16));
                i += 2;
            }
            else if (body[i] == '=' && i + 1 < body.Length && body[i + 1] == '\n')
            {
                i++;
            }
            else
            {
                bytes.Add((byte)body[i]);
            }
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static string HtmlToText(string html)
    {
        var withoutScripts = Regex.Replace(html, @"<(script|style)[\s\S]*?</\1>", " ", RegexOptions.IgnoreCase);
        var text = Regex.Replace(withoutScripts, "<[^>]+>", " ");
        return WebUtility.HtmlDecode(Regex.Replace(text, @"\s+", " ")).Trim();
    }

    private static string Decode(byte[] data)
    {
        try
        {
            return Encoding.UTF8.GetString(data);
        }
        catch (DecoderFallbackException ex)
        {
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "The email message is not valid text.", ex);
        }
    }
}
