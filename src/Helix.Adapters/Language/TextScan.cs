using System.Collections.Frozen;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

namespace Helix.Adapters.Language;

/// <summary>Lexeme classes produced by the low-level scanner. Values match <see cref="Helix.LexemeKind"/>.</summary>
public enum ScanKind
{
    Word = 0,
    Number = 1,
    Date = 2,
    Email = 3,
    Url = 4,
    Identifier = 5,
    Formula = 6
}

/// <summary>One scanned token with UTF-16 offsets into the source text.</summary>
public readonly struct ScanToken
{
    public ScanToken(int start, int length, ScanKind kind, int script)
    {
        Start = start;
        Length = length;
        Kind = kind;
        Script = script;
    }

    public int Start { get; }
    public int Length { get; }
    public ScanKind Kind { get; }
    /// <summary>0 Latin, 1 Greek, 2 Cyrillic, -1 for non-word tokens.</summary>
    public int Script { get; }
}

/// <summary>Span scanners for lexing, splitting, and trigram preparation.</summary>
public static class TextScan
{
    public const int ScriptLatin = 0;
    public const int ScriptGreek = 1;
    public const int ScriptCyrillic = 2;

    private static readonly FrozenSet<string> CompoundingLanguages =
        FrozenSet.ToFrozenSet(["da", "de", "et", "fi", "hu", "nl", "sv"], StringComparer.Ordinal);

    /// <summary>True when the language commonly forms closed compounds.</summary>
    public static bool SupportsCompounding(string? language)
    {
        if (string.IsNullOrEmpty(language))
            return false;
        var code = language;
        var separator = code.IndexOfAny(['-', '_']);
        if (separator >= 0)
            code = code[..separator];
        return CompoundingLanguages.Contains(code.ToLowerInvariant());
    }

    /// <summary>Counts Unicode scalar values. Unpaired surrogates count as one scalar.</summary>
    public static int CountScalars(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
            return 0;
        var lows = CountLowSurrogates(text);
        var count = text.Length - lows;
        return count < 0 ? 0 : count;
    }

    /// <summary>Writes the UTF-16 start index of each scalar. Returns the scalar count.</summary>
    public static int FillScalarStarts(ReadOnlySpan<char> text, Span<int> starts)
    {
        var written = 0;
        var i = 0;
        while (i < text.Length)
        {
            if (written >= starts.Length)
                break;
            starts[written++] = i;
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                i += 2;
            else
                i += 1;
        }
        return written;
    }

    /// <summary>Returns grapheme start indexes, including a final sentinel equal to text.Length.</summary>
    public static int[] GraphemeStarts(string text)
    {
        if (string.IsNullOrEmpty(text))
            return [0];
        var starts = new List<int>(text.Length + 1);
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
            starts.Add(enumerator.ElementIndex);
        starts.Add(text.Length);
        return [.. starts];
    }

    /// <summary>Tokenizes NFC text into words and protected tokens. Punctuation is omitted.</summary>
    public static ScanToken[] Tokenize(string text)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        var tokens = new List<ScanToken>(Math.Max(4, text.Length / 6));
        var i = 0;
        while (i < text.Length)
        {
            i = SkipWhitespace(text, i);
            if (i >= text.Length)
                break;

            if (TryFormula(text, i, out var formulaLength))
            {
                tokens.Add(new ScanToken(i, formulaLength, ScanKind.Formula, -1));
                i += formulaLength;
                continue;
            }

            if (TryUrl(text, i, out var length) ||
                TryEmail(text, i, out length) ||
                TryDate(text, i, out length) ||
                TryNumber(text, i, out length) ||
                TryIdentifier(text, i, out length))
            {
                var kind = ClassifyProtected(text, i, length);
                tokens.Add(new ScanToken(i, length, kind, -1));
                i += length;
                continue;
            }

            var script = ScriptOf(text, i);
            if (script >= 0)
            {
                length = ConsumeWord(text, i, script);
                if (length > 0)
                {
                    tokens.Add(new ScanToken(i, length, ScanKind.Word, script));
                    i += length;
                    continue;
                }
            }

            i += char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
        }

        return [.. tokens];
    }

    private static bool TryFormula(string text, int start, out int length)
    {
        length = 0;
        foreach (var (formulaStart, formulaLength) in FormulaScan.Find(text))
        {
            if (formulaStart == start)
            {
                length = formulaLength;
                return true;
            }
            if (formulaStart > start)
                return false;
        }
        return false;
    }

    /// <summary>Finds the next line break at or after <paramref name="start"/>.</summary>
    public static int IndexOfLineBreak(ReadOnlySpan<char> text, int start)
    {
        if (start < 0)
            start = 0;
        if (start >= text.Length)
            return -1;
        var slice = text[start..];
        var relative = IndexOfLineBreakCore(slice);
        return relative < 0 ? -1 : start + relative;
    }

    private static ScanKind ClassifyProtected(string text, int start, int length)
    {
        if (TryUrl(text, start, out var url) && url == length)
            return ScanKind.Url;
        if (TryEmail(text, start, out var email) && email == length)
            return ScanKind.Email;
        if (TryDate(text, start, out var date) && date == length)
            return ScanKind.Date;
        if (TryNumber(text, start, out var number) && number == length)
            return ScanKind.Number;
        return ScanKind.Identifier;
    }

    private static int CountLowSurrogates(ReadOnlySpan<char> text)
    {
        var data = MemoryMarshal.Cast<char, ushort>(text);
        var count = 0;
        var i = 0;
        if (Vector256.IsHardwareAccelerated && data.Length >= Vector256<ushort>.Count)
        {
            var low = Vector256.Create((ushort)0xDC00);
            var high = Vector256.Create((ushort)0xDFFF);
            ref var origin = ref MemoryMarshal.GetReference(data);
            for (; i <= data.Length - Vector256<ushort>.Count; i += Vector256<ushort>.Count)
            {
                var values = Vector256.LoadUnsafe(ref origin, (nuint)i);
                var mask = Vector256.GreaterThanOrEqual(values, low) & Vector256.LessThanOrEqual(values, high);
                count += BitOperations.PopCount(mask.ExtractMostSignificantBits());
            }
        }
        else if (Vector128.IsHardwareAccelerated && data.Length >= Vector128<ushort>.Count)
        {
            var low = Vector128.Create((ushort)0xDC00);
            var high = Vector128.Create((ushort)0xDFFF);
            ref var origin = ref MemoryMarshal.GetReference(data);
            for (; i <= data.Length - Vector128<ushort>.Count; i += Vector128<ushort>.Count)
            {
                var values = Vector128.LoadUnsafe(ref origin, (nuint)i);
                var mask = Vector128.GreaterThanOrEqual(values, low) & Vector128.LessThanOrEqual(values, high);
                count += BitOperations.PopCount(mask.ExtractMostSignificantBits());
            }
        }

        for (; i < data.Length; i++)
        {
            var value = data[i];
            if (value >= 0xDC00 && value <= 0xDFFF)
                count++;
        }
        return count;
    }

    private static int IndexOfLineBreakCore(ReadOnlySpan<char> text)
    {
        var data = MemoryMarshal.Cast<char, ushort>(text);
        var i = 0;
        if (Vector256.IsHardwareAccelerated && data.Length >= Vector256<ushort>.Count)
        {
            var lf = Vector256.Create((ushort)'\n');
            var cr = Vector256.Create((ushort)'\r');
            ref var origin = ref MemoryMarshal.GetReference(data);
            for (; i <= data.Length - Vector256<ushort>.Count; i += Vector256<ushort>.Count)
            {
                var values = Vector256.LoadUnsafe(ref origin, (nuint)i);
                var mask = Vector256.Equals(values, lf) | Vector256.Equals(values, cr);
                var bits = mask.ExtractMostSignificantBits();
                if (bits != 0)
                    return i + BitOperations.TrailingZeroCount(bits);
            }
        }

        for (; i < text.Length; i++)
        {
            if (text[i] is '\n' or '\r')
                return i;
        }
        return -1;
    }

    private static int SkipWhitespace(string text, int start)
    {
        var i = start;
        while (i < text.Length && char.IsWhiteSpace(text[i]))
            i++;
        return i;
    }

    private static int ScriptOf(string text, int index)
    {
        if (!Rune.TryGetRuneAt(text, index, out var rune) && !TryFallbackRune(text, index, out rune))
            return -1;
        var value = rune.Value;
        if (IsLatin(value))
            return ScriptLatin;
        if (IsGreek(value))
            return ScriptGreek;
        if (IsCyrillic(value))
            return ScriptCyrillic;
        if (Rune.IsLetter(rune))
            return ScriptLatin;
        return -1;
    }

    private static bool TryFallbackRune(string text, int index, out Rune rune)
    {
        rune = Rune.ReplacementChar;
        if (index < 0 || index >= text.Length)
            return false;
        rune = new Rune(text[index] < 0xD800 || text[index] > 0xDFFF ? text[index] : 0xFFFD);
        return true;
    }

    private static int ConsumeWord(string text, int start, int script)
    {
        var i = start;
        while (i < text.Length)
        {
            if (!Rune.TryGetRuneAt(text, i, out var rune))
            {
                if (i + 1 < text.Length && char.IsSurrogatePair(text[i], text[i + 1]))
                    break;
                i++;
                continue;
            }

            var value = rune.Value;
            if (IsLetterOfScript(value, script) || IsCombining(value))
            {
                i += rune.Utf16SequenceLength;
                continue;
            }

            if ((value is '\'' or '\u2019' or '-') && i + rune.Utf16SequenceLength < text.Length)
            {
                var next = i + rune.Utf16SequenceLength;
                var nextScript = ScriptOf(text, next);
                if (nextScript == script)
                {
                    i = next;
                    continue;
                }
            }
            break;
        }
        return i - start;
    }

    private static bool TryUrl(string text, int start, out int length)
    {
        length = 0;
        var prefix =
            StartsWithIgnoreCase(text, start, "https://") ? 8
            : StartsWithIgnoreCase(text, start, "http://") ? 7
            : StartsWithIgnoreCase(text, start, "www.") ? 4
            : 0;
        if (prefix == 0)
            return false;

        var i = start + prefix;
        if (i >= text.Length || char.IsWhiteSpace(text[i]))
            return false;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c) || c is '<' or '>' or '"' or '\'' or ')' or ']' or '}')
                break;
            i++;
        }

        i = TrimUrlEnd(text, start, i);
        length = i - start;
        return length > prefix && HasUrlBoundary(text, start, length);
    }

    private static int TrimUrlEnd(string text, int start, int end)
    {
        while (end > start && text[end - 1] is '.' or ',' or ';' or ':' or '!' or '?')
            end--;
        return end;
    }

    private static bool TryEmail(string text, int start, out int length)
    {
        length = 0;
        if (start > 0 && IsEmailChar(text[start - 1]))
            return false;
        var i = start;
        var at = -1;
        var dots = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '@')
            {
                if (at >= 0 || i == start)
                    return false;
                at = i;
                i++;
                continue;
            }
            if (c == '.')
            {
                if (at >= 0)
                    dots++;
                i++;
                continue;
            }
            if (!IsEmailChar(c))
                break;
            i++;
        }
        if (at < 0 || dots == 0 || at == start || i - at < 4)
            return false;
        if (text[i - 1] == '.' || text[at + 1] == '.')
            return false;
        length = i - start;
        return HasUrlBoundary(text, start, length);
    }

    private static bool TryDate(string text, int start, out int length)
    {
        length = 0;
        if (start > 0 && char.IsLetterOrDigit(text[start - 1]))
            return false;

        // yyyy-mm-dd / yyyy.mm.dd / yyyy/mm/dd
        if (TryDateParts(text, start, yearFirst: true, out length))
            return HasUrlBoundary(text, start, length);
        // dd-mm-yyyy / dd.mm.yyyy / dd/mm/yyyy
        if (TryDateParts(text, start, yearFirst: false, out length))
            return HasUrlBoundary(text, start, length);
        return false;
    }

    private static bool TryDateParts(string text, int start, bool yearFirst, out int length)
    {
        length = 0;
        var i = start;
        if (!TakeDigits(text, ref i, yearFirst ? 4 : 1, yearFirst ? 4 : 2))
            return false;
        if (i >= text.Length || text[i] is not ('-' or '.' or '/'))
            return false;
        var sep = text[i++];
        if (!TakeDigits(text, ref i, 1, 2))
            return false;
        if (i >= text.Length || text[i] != sep)
            return false;
        i++;
        if (!TakeDigits(text, ref i, yearFirst ? 1 : 2, yearFirst ? 2 : 4))
            return false;
        if (i < text.Length && char.IsLetterOrDigit(text[i]))
            return false;
        length = i - start;
        return length >= 6;
    }

    private static bool TryNumber(string text, int start, out int length)
    {
        length = 0;
        if (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] is '_' or '.'))
            return false;
        var i = start;
        if (i < text.Length && text[i] is '+' or '-')
            i++;
        if (i >= text.Length || !char.IsDigit(text[i]))
            return false;

        var sawDigit = false;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsDigit(c))
            {
                sawDigit = true;
                i++;
                continue;
            }
            if ((c is '.' or ',' or '\u00A0' or ' ' or '\'') && i + 1 < text.Length && char.IsDigit(text[i + 1]))
            {
                i++;
                continue;
            }
            break;
        }
        if (!sawDigit)
            return false;
        if (i < text.Length && (char.IsLetter(text[i]) || text[i] == '_'))
            return false;
        length = i - start;
        return length > 0;
    }

    private static bool TryIdentifier(string text, int start, out int length)
    {
        length = 0;
        if (start > 0 && IsIdentifierChar(text[start - 1]))
            return false;
        var i = start;
        var letters = 0;
        var digits = 0;
        while (i < text.Length && IsIdentifierChar(text[i]))
        {
            var c = text[i];
            if (char.IsLetter(c))
                letters++;
            else if (char.IsDigit(c))
                digits++;
            i++;
        }
        if (i == start)
            return false;
        if (letters == 0)
            return false;
        var hasUnderscore = text.AsSpan(start, i - start).Contains('_');
        if (digits == 0 && !hasUnderscore)
            return false;
        if (i < text.Length && char.IsLetterOrDigit(text[i]))
            return false;
        length = i - start;
        return true;
    }

    private static bool TakeDigits(string text, ref int index, int min, int max)
    {
        var start = index;
        var limit = Math.Min(text.Length, start + max);
        while (index < limit && char.IsDigit(text[index]))
            index++;
        return index - start >= min;
    }

    private static bool HasUrlBoundary(string text, int start, int length)
    {
        var end = start + length;
        if (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '_' or '@'))
            return false;
        return true;
    }

    private static bool StartsWithIgnoreCase(string text, int start, string prefix)
    {
        if (start < 0 || start + prefix.Length > text.Length)
            return false;
        return text.AsSpan(start, prefix.Length).Equals(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsEmailChar(char c) =>
        char.IsLetterOrDigit(c) || c is '.' or '_' or '%' or '+' or '-';

    private static bool IsIdentifierChar(char c) =>
        char.IsLetterOrDigit(c) || c is '_' or '-';

    private static bool IsCombining(int value) =>
        value is >= 0x0300 and <= 0x036F
        || value is >= 0x1AB0 and <= 0x1AFF
        || value is >= 0x1DC0 and <= 0x1DFF
        || value is >= 0x20D0 and <= 0x20FF
        || value is >= 0xFE20 and <= 0xFE2F;

    private static bool IsLatin(int value) =>
        value is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')
        || value is >= 0x00C0 and <= 0x024F
        || value is >= 0x1E00 and <= 0x1EFF
        || value is >= 0x2C60 and <= 0x2C7F
        || value is >= 0xA720 and <= 0xA7FF
        || value is >= 0xAB30 and <= 0xAB6F;

    private static bool IsGreek(int value) =>
        value is >= 0x0370 and <= 0x03FF
        || value is >= 0x1F00 and <= 0x1FFF;

    private static bool IsCyrillic(int value) =>
        value is >= 0x0400 and <= 0x052F
        || value is >= 0x2DE0 and <= 0x2DFF
        || value is >= 0xA640 and <= 0xA69F;

    private static readonly Func<int, bool>[] ScriptLetters =
    [
        IsLatin,
        IsGreek,
        IsCyrillic
    ];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsLetterOfScript(int value, int script) =>
        (uint)script < (uint)ScriptLetters.Length && ScriptLetters[script](value);
}
