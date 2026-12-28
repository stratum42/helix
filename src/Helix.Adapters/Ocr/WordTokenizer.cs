using Helix;
using Helix.Adapters.Contracts;
using Sdcb.SimdPaddleOCR;

namespace Helix.Adapters.Ocr;

internal static class WordTokenizer
{
    public static List<RecognizedToken> FromLine(
        PaddleOcrLine line,
        string engine,
        string modelVersion,
        int imageWidth,
        int imageHeight)
    {
        var text = line.Text?.Trim() ?? "";
        if (text.Length == 0)
            return [];

        var lineBounds = Clamp(BoxOf(line.Box), imageWidth, imageHeight);
        if (TrySplitByCharacters(line, text, engine, modelVersion, imageWidth, imageHeight, out var tokens))
            return tokens;
        return SplitProportionally(text, lineBounds, line.RecognitionScore, engine, modelVersion);
    }

    public static List<RecognizedToken> SplitProportionally(
        string text,
        BoundingBox lineBounds,
        double confidence,
        string engine,
        string modelVersion)
    {
        var words = SplitWords(text);
        if (words.Count == 0)
            return [];
        if (words.Count == 1)
        {
            return
            [
                new RecognizedToken(words[0], lineBounds, confidence, engine, modelVersion)
            ];
        }

        var total = 0;
        foreach (var word in words)
            total += word.Length;
        total += words.Count - 1;
        var tokens = new List<RecognizedToken>(words.Count);
        var cursor = 0;
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            var start = total == 0 ? 0 : (double)cursor / total;
            cursor += word.Length;
            var end = total == 0 ? 1 : (double)cursor / total;
            cursor += 1;
            var x = lineBounds.X + lineBounds.Width * start;
            var width = Math.Max(1, lineBounds.Width * (end - start));
            tokens.Add(new RecognizedToken(
                word,
                new BoundingBox { X = x, Y = lineBounds.Y, Width = width, Height = lineBounds.Height },
                confidence,
                engine,
                modelVersion));
        }
        return tokens;
    }

    private static bool TrySplitByCharacters(
        PaddleOcrLine line,
        string text,
        string engine,
        string modelVersion,
        int imageWidth,
        int imageHeight,
        out List<RecognizedToken> tokens)
    {
        tokens = [];
        PaddleOcrCharacterBox[] boxes;
        try
        {
            boxes = line.EstimateCharacterBoxes();
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        if (boxes is null || boxes.Length == 0)
            return false;

        var words = SplitWords(text);
        if (words.Count == 0)
            return false;

        var cursor = 0;
        foreach (var word in words)
        {
            while (cursor < boxes.Length && IsGap(boxes[cursor].Text))
                cursor++;
            if (cursor >= boxes.Length)
                return false;

            var start = cursor;
            var consumed = 0;
            while (cursor < boxes.Length && consumed < word.Length)
            {
                var piece = boxes[cursor].Text ?? "";
                if (IsGap(piece))
                    break;
                consumed += piece.Length;
                cursor++;
            }

            if (consumed == 0)
                return false;

            var bounds = Union(boxes, start, cursor, imageWidth, imageHeight);
            var confidence = MeanScore(boxes, start, cursor, line.RecognitionScore);
            tokens.Add(new RecognizedToken(word, bounds, confidence, engine, modelVersion));
        }

        return tokens.Count == words.Count;
    }

    private static List<string> SplitWords(string text)
    {
        var words = new List<string>();
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var end = i == text.Length || char.IsWhiteSpace(text[i]);
            if (!end)
            {
                if (start < 0)
                    start = i;
                continue;
            }
            if (start >= 0)
            {
                words.Add(text[start..i]);
                start = -1;
            }
        }
        return words;
    }

    private static bool IsGap(string? text) => string.IsNullOrEmpty(text) || text.All(char.IsWhiteSpace);

    private static BoundingBox BoxOf(PaddleOcrDetectionBox box)
    {
        var left = Math.Min(Math.Min(box.X1, box.X2), Math.Min(box.X3, box.X4));
        var top = Math.Min(Math.Min(box.Y1, box.Y2), Math.Min(box.Y3, box.Y4));
        var right = Math.Max(Math.Max(box.X1, box.X2), Math.Max(box.X3, box.X4));
        var bottom = Math.Max(Math.Max(box.Y1, box.Y2), Math.Max(box.Y3, box.Y4));
        return BoundingBox.FromEdges(left, top, right, bottom);
    }

    private static BoundingBox Union(PaddleOcrCharacterBox[] boxes, int start, int end, int width, int height)
    {
        var left = double.PositiveInfinity;
        var top = double.PositiveInfinity;
        var right = double.NegativeInfinity;
        var bottom = double.NegativeInfinity;
        for (var i = start; i < end; i++)
        {
            var box = boxes[i];
            left = Math.Min(left, Math.Min(Math.Min(box.X1, box.X2), Math.Min(box.X3, box.X4)));
            top = Math.Min(top, Math.Min(Math.Min(box.Y1, box.Y2), Math.Min(box.Y3, box.Y4)));
            right = Math.Max(right, Math.Max(Math.Max(box.X1, box.X2), Math.Max(box.X3, box.X4)));
            bottom = Math.Max(bottom, Math.Max(Math.Max(box.Y1, box.Y2), Math.Max(box.Y3, box.Y4)));
        }
        return Clamp(BoundingBox.FromEdges(left, top, right, bottom), width, height);
    }

    private static double MeanScore(PaddleOcrCharacterBox[] boxes, int start, int end, double fallback)
    {
        if (end <= start)
            return fallback;
        double sum = 0;
        for (var i = start; i < end; i++)
            sum += boxes[i].Score;
        return sum / (end - start);
    }

    private static BoundingBox Clamp(BoundingBox box, int width, int height)
    {
        var left = Math.Clamp(box.X, 0, Math.Max(0, width - 1));
        var top = Math.Clamp(box.Y, 0, Math.Max(0, height - 1));
        var right = Math.Clamp(box.Right, left + 0.5, width);
        var bottom = Math.Clamp(box.Bottom, top + 0.5, height);
        return BoundingBox.FromEdges(left, top, right, bottom);
    }
}
