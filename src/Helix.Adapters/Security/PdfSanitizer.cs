using System.Collections.Frozen;
using Helix;
using Helix.Adapters.Contracts;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Tokens;
using UglyToad.PdfPig.Writer;

namespace Helix.Adapters.Security;

/// <summary>
/// Object-level PDF rewrite that strips JavaScript, launch actions, and oversized embedded files
/// while preserving pages, forms, and safe annotations. Incremental revisions are collapsed.
/// </summary>
public static class PdfSanitizer
{
    private static readonly FrozenSet<string> DroppedStreamTypes = FrozenSet.ToFrozenSet(
        ["ObjStm", "XRef"], StringComparer.Ordinal);

    public static byte[] Sanitize(byte[] bytes, SecurityBudget budget, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentNullException.ThrowIfNull(budget);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using var document = PdfDocument.Open(bytes, LenientOptions());
            budget.CheckPages(document.NumberOfPages);

            var rewritten = Rewrite(document, budget, cancellationToken);
            Verify(rewritten, document.NumberOfPages, document.TryGetForm(out _), cancellationToken);
            return rewritten;
        }
        catch (HelixException)
        {
            throw;
        }
        catch (UglyToad.PdfPig.Exceptions.PdfDocumentEncryptedException ex)
        {
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Encrypted PDF documents cannot be sanitized.", ex);
        }
        catch (PdfDocumentFormatException ex)
        {
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "PDF document could not be sanitized.", ex);
        }
        catch (PdfDocumentStackDepthException ex)
        {
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "PDF document could not be sanitized.", ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "PDF document could not be sanitized.", ex);
        }
        catch (IOException ex)
        {
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "PDF document could not be sanitized.", ex);
        }
    }

    public static bool ContainsActiveContent(ReadOnlySpan<byte> data)
        => ByteScan.ContainsAnyPdfName(data, "/JavaScript"u8, "/JS"u8, "/Launch"u8);

    private static ParsingOptions LenientOptions() => new()
    {
        UseLenientParsing = true,
        SkipMissingFonts = true
    };

    private static byte[] Rewrite(PdfDocument document, SecurityBudget budget, CancellationToken cancellationToken)
    {
        var structure = document.Structure;
        var objects = new Dictionary<long, IToken>();
        var dropped = new HashSet<long>();

        foreach (var pair in structure.CrossReferenceTable.ObjectOffsets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var number = pair.Key.ObjectNumber;
            if (number <= 0)
                continue;

            ObjectToken loaded;
            try
            {
                loaded = structure.GetObject(pair.Key);
            }
            catch (PdfDocumentFormatException)
            {
                dropped.Add(number);
                continue;
            }

            if (loaded?.Data is null)
            {
                dropped.Add(number);
                continue;
            }

            var sanitized = SanitizeToken(loaded.Data, document, budget, dropped, depth: 0, cancellationToken);
            if (sanitized is null)
                dropped.Add(number);
            else
                objects[number] = sanitized;
        }

        var resolved = new Dictionary<long, IToken>(objects.Count);
        foreach (var pair in objects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cleaned = ReplaceDropped(pair.Value, dropped, depth: 0);
            if (cleaned is null)
                continue;
            resolved[pair.Key] = cleaned;
        }

        if (resolved.Count == 0)
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "PDF rewrite produced no objects.");

        return Write(resolved, structure.Trailer.Root, structure.Trailer.Info);
    }

    private static IToken? SanitizeToken(
        IToken token,
        PdfDocument document,
        SecurityBudget budget,
        HashSet<long> dropped,
        int depth,
        CancellationToken cancellationToken)
    {
        if (depth > 64)
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "PDF object graph is too deeply nested.");
        cancellationToken.ThrowIfCancellationRequested();

        return token switch
        {
            DictionaryToken dictionary => SanitizeDictionary(dictionary, document, budget, dropped, depth, cancellationToken),
            StreamToken stream => SanitizeStream(stream, document, budget, dropped, depth, cancellationToken),
            ArrayToken array => SanitizeArray(array, document, budget, dropped, depth, cancellationToken),
            IndirectReferenceToken reference => dropped.Contains(reference.Data.ObjectNumber) ? NullToken.Instance : reference,
            _ => token
        };
    }

    private static IToken? SanitizeDictionary(
        DictionaryToken dictionary,
        PdfDocument document,
        SecurityBudget budget,
        HashSet<long> dropped,
        int depth,
        CancellationToken cancellationToken)
    {
        if (IsDangerousAction(dictionary) || IsJavaScriptContainer(dictionary))
            return null;

        var type = NameOf(dictionary, "Type");
        if (type is "ObjStm" or "XRef")
            return null;

        var data = new Dictionary<string, IToken>(dictionary.Data.Count, StringComparer.Ordinal);
        foreach (var pair in dictionary.Data)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ShouldDropKey(pair.Key, dictionary))
                continue;

            var value = SanitizeToken(pair.Value, document, budget, dropped, depth + 1, cancellationToken);
            if (value is null || value is NullToken)
            {
                if (pair.Key is "A" or "AA" or "OpenAction" or "JS" or "JavaScript")
                    continue;
                if (value is null)
                    continue;
            }

            data[pair.Key] = value ?? NullToken.Instance;
        }

        if (type == "Filespec" || dictionary.ContainsKey(NameToken.Ef) || dictionary.ContainsKey(NameToken.EmbeddedFiles))
        {
            if (!KeepEmbeddedFiles(dictionary, data, document, budget))
                return type == "Filespec" ? null : ToDictionary(data);
        }

        return ToDictionary(data);
    }

    private static IToken? SanitizeStream(
        StreamToken stream,
        PdfDocument document,
        SecurityBudget budget,
        HashSet<long> dropped,
        int depth,
        CancellationToken cancellationToken)
    {
        var dictionary = stream.StreamDictionary;
        var type = NameOf(dictionary, "Type");
        if (type is not null && DroppedStreamTypes.Contains(type))
            return null;
        if (IsDangerousAction(dictionary) || type == "EmbeddedFile" && EmbeddedFileExceeds(stream, document, budget))
            return null;
        if (NameOf(dictionary, "Subtype") == "JavaScript" || dictionary.ContainsKey(NameToken.Js))
            return null;

        var sanitizedDictionary = SanitizeDictionary(dictionary, document, budget, dropped, depth, cancellationToken) as DictionaryToken;
        if (sanitizedDictionary is null)
            return null;

        var payload = stream.Data.ToArray();
        sanitizedDictionary = sanitizedDictionary.With(NameToken.Length, new NumericToken(payload.Length));
        return new StreamToken(sanitizedDictionary, payload);
    }

    private static ArrayToken SanitizeArray(
        ArrayToken array,
        PdfDocument document,
        SecurityBudget budget,
        HashSet<long> dropped,
        int depth,
        CancellationToken cancellationToken)
    {
        var items = new List<IToken>(array.Length);
        foreach (var item in array.Data)
        {
            var sanitized = SanitizeToken(item, document, budget, dropped, depth + 1, cancellationToken);
            if (sanitized is null || sanitized is NullToken)
                continue;
            items.Add(sanitized);
        }
        return new ArrayToken(items);
    }

    private static IToken? ReplaceDropped(IToken token, HashSet<long> dropped, int depth)
    {
        if (depth > 64)
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "PDF object graph is too deeply nested.");

        switch (token)
        {
            case IndirectReferenceToken reference:
                return dropped.Contains(reference.Data.ObjectNumber) ? NullToken.Instance : reference;
            case DictionaryToken dictionary:
            {
                var data = new Dictionary<string, IToken>(dictionary.Data.Count, StringComparer.Ordinal);
                foreach (var pair in dictionary.Data)
                {
                    var value = ReplaceDropped(pair.Value, dropped, depth + 1);
                    if (value is null || value is NullToken && pair.Key is "A" or "AA" or "OpenAction" or "Parent" or "P")
                    {
                        if (pair.Key is "A" or "AA" or "OpenAction")
                            continue;
                    }
                    if (value is not null)
                        data[pair.Key] = value;
                }
                return ToDictionary(data);
            }
            case StreamToken stream:
            {
                var dictionary = ReplaceDropped(stream.StreamDictionary, dropped, depth + 1) as DictionaryToken
                    ?? stream.StreamDictionary;
                return new StreamToken(dictionary, stream.Data);
            }
            case ArrayToken array:
            {
                var items = new List<IToken>(array.Length);
                foreach (var item in array.Data)
                {
                    var value = ReplaceDropped(item, dropped, depth + 1);
                    if (value is null || value is NullToken)
                        continue;
                    items.Add(value);
                }
                return new ArrayToken(items);
            }
            default:
                return token;
        }
    }

    private static bool KeepEmbeddedFiles(
        DictionaryToken original,
        Dictionary<string, IToken> data,
        PdfDocument document,
        SecurityBudget budget)
    {
        if (!original.TryGet(NameToken.Ef, out IToken? efToken) && !original.TryGet(NameToken.EmbeddedFiles, out efToken))
            return true;

        var resolved = Resolve(efToken, document);
        if (resolved is StreamToken stream)
            return !EmbeddedFileExceeds(stream, document, budget);

        if (resolved is DictionaryToken dictionary)
        {
            foreach (var pair in dictionary.Data)
            {
                var file = Resolve(pair.Value, document);
                if (file is StreamToken embedded && EmbeddedFileExceeds(embedded, document, budget))
                {
                    data.Remove("EF");
                    data.Remove("EmbeddedFiles");
                    return !(original.TryGet(NameToken.Type, out NameToken type) && type.Data == "Filespec");
                }
            }
        }

        return true;
    }

    private static bool EmbeddedFileExceeds(StreamToken stream, PdfDocument document, SecurityBudget budget)
    {
        var decoded = DecodeStream(stream, document);
        return decoded.LongLength > budget.Limits.MaxUncompressedBytes
            || decoded.LongLength / (double)Math.Max(1, stream.Data.Length) > budget.Limits.MaxExpansionRatio;
    }

    private static byte[] DecodeStream(StreamToken stream, PdfDocument document)
    {
        try
        {
            var filters = document.Structure.FilterProvider.GetFilters(stream.StreamDictionary, document.Structure.TokenScanner);
            Memory<byte> current = stream.Data;
            var index = 0;
            foreach (var filter in filters)
            {
                if (!filter.IsSupported)
                    return stream.Data.ToArray();
                current = filter.Decode(current, stream.StreamDictionary, document.Structure.FilterProvider, index++);
            }
            return current.ToArray();
        }
        catch (PdfDocumentFormatException)
        {
            return stream.Data.ToArray();
        }
        catch (InvalidOperationException)
        {
            return stream.Data.ToArray();
        }
    }

    private static IToken? Resolve(IToken token, PdfDocument document)
    {
        if (token is IndirectReferenceToken reference)
        {
            try
            {
                return document.Structure.GetObject(reference.Data)?.Data;
            }
            catch (PdfDocumentFormatException)
            {
                return null;
            }
        }
        return token;
    }

    private static bool ShouldDropKey(string key, DictionaryToken dictionary)
    {
        if (key is "JS" or "JavaScript")
            return true;
        if (key is "OpenAction" or "AA" && dictionary.Data.TryGetValue(key, out var value) && value is DictionaryToken action && IsDangerousAction(action))
            return true;
        return false;
    }

    private static bool IsDangerousAction(DictionaryToken dictionary)
    {
        var subtype = NameOf(dictionary, "S");
        return subtype is not null && (subtype == "JavaScript" || subtype == "Launch");
    }

    private static bool IsJavaScriptContainer(DictionaryToken dictionary)
        => dictionary.ContainsKey(NameToken.Js) && (NameOf(dictionary, "S") == "JavaScript" || dictionary.ContainsKey(NameToken.JavaScript));

    private static string? NameOf(DictionaryToken dictionary, string key)
    {
        if (!dictionary.Data.TryGetValue(key, out var token))
            return null;
        return token switch
        {
            NameToken name => name.Data,
            _ => null
        };
    }

    private static DictionaryToken ToDictionary(Dictionary<string, IToken> data)
    {
        var mapped = new Dictionary<NameToken, IToken>(data.Count);
        foreach (var pair in data)
            mapped[NameToken.Create(pair.Key)] = pair.Value;
        return new DictionaryToken(mapped);
    }

    private static byte[] Write(Dictionary<long, IToken> objects, IndirectReference root, IToken? info)
    {
        using var output = new MemoryStream();
        output.Write("%PDF-1.7\n"u8);
        output.Write([(byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n']);

        var offsets = new Dictionary<IndirectReference, long>();
        foreach (var number in objects.Keys.OrderBy(n => n))
        {
            var reference = new IndirectReference(number, 0);
            offsets[reference] = output.Position;
            using var payload = new MemoryStream();
            TokenWriter.Instance.WriteToken(objects[number], payload);
            TokenWriter.Instance.WriteObject(number, 0, payload.ToArray(), output);
        }

        IndirectReference? infoReference = info is IndirectReferenceToken infoToken ? infoToken.Data : null;
        TokenWriter.Instance.WriteCrossReferenceTable(offsets, root, output, infoReference, null);
        return output.ToArray();
    }

    private static void Verify(byte[] rewritten, int expectedPages, bool hadForm, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ContainsActiveContent(rewritten))
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "PDF active content could not be removed.");

        using var check = PdfDocument.Open(rewritten, LenientOptions());
        if (check.NumberOfPages != expectedPages)
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Sanitized PDF page count changed unexpectedly.");
        if (hadForm && !check.TryGetForm(out _))
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Sanitized PDF lost its form fields.");
    }
}
