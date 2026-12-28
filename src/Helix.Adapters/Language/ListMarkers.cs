using System.Text;
using System.Text.RegularExpressions;

namespace Helix.Adapters.Language;

/// <summary>Recognizes decimal, letter, roman, and bullet list markers.</summary>
public static partial class ListMarkers
{
    private static readonly HashSet<char> Bullets =
    [
        '•', '●', '○', '▪', '▫', '◦', '‣', '∙', '·', '■', '□', '◆', '◇', '►', '▸', '–', '—', '-', '*'
    ];

    [GeneratedRegex(@"^\s*(?<marker>(?:\(?\d{1,3}[.)])|(?:\(?[A-Za-z][.)])|(?:\(?[ivxlcdmIVXLCDM]{1,8}[.)]))\s+", RegexOptions.CultureInvariant)]
    private static partial Regex OrderedPattern();

    /// <summary>Returns the marker text when <paramref name="text"/> starts with a list marker.</summary>
    public static bool TryRead(string? text, out string marker, out bool ordered)
    {
        marker = "";
        ordered = false;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var trimmed = text.TrimStart();
        if (trimmed.Length == 0)
            return false;

        if (Bullets.Contains(trimmed[0]) && (trimmed.Length == 1 || char.IsWhiteSpace(trimmed[1]) || trimmed[0] is '•' or '●' or '○' or '▪' or '▫' or '◦'))
        {
            marker = trimmed[0].ToString();
            ordered = false;
            return true;
        }

        var match = OrderedPattern().Match(text);
        if (!match.Success)
            return false;

        marker = match.Groups["marker"].Value;
        var body = marker.Trim('(', ')', '.', ' ');
        if (body.Length == 0)
            return false;
        if (body.All(char.IsDigit))
        {
            ordered = true;
            return true;
        }

        if (IsRoman(body))
        {
            ordered = true;
            return true;
        }

        if (body.Length == 1 && char.IsLetter(body[0]))
        {
            ordered = true;
            return true;
        }

        return false;
    }

    public static bool IsOrdered(string? text) => TryRead(text, out _, out var ordered) && ordered;

    public static bool IsListItem(string? text) => TryRead(text, out _, out _);

    /// <summary>Renders a Word numbering label for the given format and one-based index.</summary>
    public static string Render(string format, int index, string bullet)
    {
        if (index < 1)
            index = 1;
        return format switch
        {
            "decimal" => index.ToString() + ".",
            "lowerLetter" => Letter(index, upper: false) + ".",
            "upperLetter" => Letter(index, upper: true) + ".",
            "lowerRoman" => Roman(index, upper: false) + ".",
            "upperRoman" => Roman(index, upper: true) + ".",
            "bullet" => string.IsNullOrEmpty(bullet) ? "•" : bullet,
            _ => index.ToString() + "."
        };
    }

    private static bool IsRoman(string value)
    {
        if (value.Length == 0 || value.Length > 8)
            return false;
        foreach (var ch in value)
        {
            if ("ivxlcdmIVXLCDM".IndexOf(ch) < 0)
                return false;
        }
        return RomanValue(value) > 0;
    }

    private static int RomanValue(string value)
    {
        var total = 0;
        var previous = 0;
        for (var i = value.Length - 1; i >= 0; i--)
        {
            var current = char.ToUpperInvariant(value[i]) switch
            {
                'I' => 1,
                'V' => 5,
                'X' => 10,
                'L' => 50,
                'C' => 100,
                'D' => 500,
                'M' => 1000,
                _ => 0
            };
            if (current == 0)
                return 0;
            total += current < previous ? -current : current;
            previous = current;
        }
        return total;
    }

    private static string Letter(int index, bool upper)
    {
        var builder = new StringBuilder();
        var value = index;
        while (value > 0)
        {
            value--;
            builder.Insert(0, (char)((upper ? 'A' : 'a') + value % 26));
            value /= 26;
        }
        return builder.ToString();
    }

    private static string Roman(int index, bool upper)
    {
        if (index <= 0 || index > 3999)
            return index.ToString();
        ReadOnlySpan<int> values = [1000, 900, 500, 400, 100, 90, 50, 40, 10, 9, 5, 4, 1];
        string[] symbols = ["M", "CM", "D", "CD", "C", "XC", "L", "XL", "X", "IX", "V", "IV", "I"];
        var builder = new StringBuilder();
        var remaining = index;
        for (var i = 0; i < values.Length; i++)
        {
            while (remaining >= values[i])
            {
                builder.Append(symbols[i]);
                remaining -= values[i];
            }
        }
        var text = builder.ToString();
        return upper ? text : text.ToLowerInvariant();
    }
}
