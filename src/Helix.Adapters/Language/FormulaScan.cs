namespace Helix.Adapters.Language;

/// <summary>Finds inline formula spans delimited in native text.</summary>
public static class FormulaScan
{
    private static readonly (string Open, string Close)[] Delimiters =
    [
        ("$$", "$$"),
        ("\\[", "\\]"),
        ("\\(", "\\)"),
        ("$", "$")
    ];

    /// <summary>Returns formula ranges as start and length, in source order.</summary>
    public static (int Start, int Length)[] Find(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        var ranges = new List<(int Start, int Length)>();
        var i = 0;
        while (i < text.Length)
        {
            var found = false;
            foreach (var (open, close) in Delimiters)
            {
                if (i + open.Length > text.Length || string.CompareOrdinal(text, i, open, 0, open.Length) != 0)
                    continue;
                var closeAt = text.IndexOf(close, i + open.Length, StringComparison.Ordinal);
                if (closeAt < 0)
                    continue;
                var length = closeAt + close.Length - i;
                if (length > open.Length + close.Length)
                {
                    ranges.Add((i, length));
                    i += length;
                    found = true;
                    break;
                }
            }
            if (!found)
                i++;
        }
        return [.. ranges];
    }

    public static bool Contains(string? text, int index)
    {
        foreach (var (start, length) in Find(text))
        {
            if (index >= start && index < start + length)
                return true;
        }
        return false;
    }

    public static bool IsMathFont(string? fontName)
    {
        if (string.IsNullOrWhiteSpace(fontName))
            return false;
        return fontName.Contains("Math", StringComparison.OrdinalIgnoreCase)
            || fontName.Contains("CMSY", StringComparison.OrdinalIgnoreCase)
            || fontName.Contains("CMMI", StringComparison.OrdinalIgnoreCase)
            || fontName.Contains("CMEX", StringComparison.OrdinalIgnoreCase)
            || fontName.Equals("Symbol", StringComparison.OrdinalIgnoreCase)
            || fontName.Contains("MSAM", StringComparison.OrdinalIgnoreCase)
            || fontName.Contains("MSBM", StringComparison.OrdinalIgnoreCase);
    }
}
