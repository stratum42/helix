using System.Text.RegularExpressions;

namespace Helix.Adapters.Language;

/// <summary>Shared quote and forward markers for email screenshots and RFC 5322 messages.</summary>
public static partial class EmailMarkers
{
    [GeneratedRegex(@"^\s*(>|on .+ wrote:|le .+ a écrit\s*:|am .+ schrieb.+:|el .+ escribió\s*:|il .+ ha scritto\s*:)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuotePattern();

    [GeneratedRegex(@"^\s*(-{2,}\s*(forwarded message|original message|begin forwarded message|message transféré|weitergeleitete nachricht|mensaje reenviado)\s*-{2,}|forwarded message|message transféré|weitergeleitete nachricht|mensaje reenviado)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForwardPattern();

    public static bool IsQuote(string? text) =>
        !string.IsNullOrWhiteSpace(text) && (QuotePattern().IsMatch(text) || text.TrimStart().StartsWith('>'));

    public static bool IsForward(string? text) =>
        !string.IsNullOrWhiteSpace(text) && ForwardPattern().IsMatch(text);
}
