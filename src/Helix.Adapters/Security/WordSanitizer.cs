using System.Collections.Frozen;
using DocumentFormat.OpenXml.Packaging;
using Helix;
using Helix.Adapters.Contracts;

namespace Helix.Adapters.Security;

/// <summary>Removes macros, ActiveX, OLE, and external relationships from a Word package.</summary>
public static class WordSanitizer
{
    private static readonly FrozenSet<string> ActiveUriMarkers = FrozenSet.ToFrozenSet(
    [
        "vbaproject",
        "activex",
        "ctrlprop",
        "oleobject",
        "embeddings",
        "altchunk"
    ], StringComparer.OrdinalIgnoreCase);

    public static byte[] Sanitize(byte[] bytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using var input = new MemoryStream();
            input.Write(bytes, 0, bytes.Length);
            input.Position = 0;

            using (var document = WordprocessingDocument.Open(input, true))
            {
                var main = document.MainDocumentPart
                    ?? throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Word package has no main document part.");

                DeletePart(main, main.VbaProjectPart);
                foreach (var part in main.GetPartsOfType<VbaDataPart>().ToList())
                    main.DeletePart(part);
                foreach (var part in main.EmbeddedObjectParts.ToList())
                    main.DeletePart(part);
                foreach (var part in main.EmbeddedPackageParts.ToList())
                    main.DeletePart(part);
                foreach (var part in main.AlternativeFormatImportParts.ToList())
                    main.DeletePart(part);

                RemoveActiveParts(document, cancellationToken);
                StripExternalRelationships(document);
                StripExternalRelationships(main);
                document.Save();
            }

            input.Position = 0;
            using (var verify = WordprocessingDocument.Open(input, false))
            {
                if (verify.MainDocumentPart?.Document?.Body is null)
                    throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Sanitized Word package is not a valid document.");
                AssertDisarmed(verify, cancellationToken);
            }

            return input.ToArray();
        }
        catch (HelixException)
        {
            throw;
        }
        catch (OpenXmlPackageException ex)
        {
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Word document could not be sanitized.", ex);
        }
        catch (InvalidDataException ex)
        {
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Word document could not be sanitized.", ex);
        }
        catch (IOException ex)
        {
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Word document could not be sanitized.", ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Word document could not be sanitized.", ex);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Word document could not be sanitized.", ex);
        }
    }

    private static void RemoveActiveParts(OpenXmlPartContainer container, CancellationToken cancellationToken)
    {
        foreach (var pair in container.Parts.ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = pair.OpenXmlPart.Uri.ToString();
            if (IsActiveUri(uri))
            {
                container.DeletePart(pair.OpenXmlPart);
                continue;
            }

            RemoveActiveParts(pair.OpenXmlPart, cancellationToken);
            StripExternalRelationships(pair.OpenXmlPart);
        }
    }

    private static void StripExternalRelationships(OpenXmlPartContainer container)
    {
        foreach (var relationship in container.ExternalRelationships.ToList())
            container.DeleteExternalRelationship(relationship.Id);

        foreach (var relationship in container.HyperlinkRelationships.ToList())
        {
            if (relationship.IsExternal)
                container.DeleteReferenceRelationship(relationship);
        }
    }

    private static void AssertDisarmed(WordprocessingDocument document, CancellationToken cancellationToken)
    {
        if (document.MainDocumentPart?.VbaProjectPart is not null)
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Word macros could not be removed.");
        AssertContainerDisarmed(document, cancellationToken);
    }

    private static void AssertContainerDisarmed(OpenXmlPartContainer container, CancellationToken cancellationToken)
    {
        if (container.ExternalRelationships.Any() || container.HyperlinkRelationships.Any(r => r.IsExternal))
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Word external relationships could not be removed.");

        foreach (var pair in container.Parts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsActiveUri(pair.OpenXmlPart.Uri.ToString()))
                throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Word active content could not be removed.");
            AssertContainerDisarmed(pair.OpenXmlPart, cancellationToken);
        }
    }

    private static bool IsActiveUri(string uri)
    {
        foreach (var marker in ActiveUriMarkers)
        {
            if (uri.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void DeletePart(OpenXmlPartContainer container, OpenXmlPart? part)
    {
        if (part is not null)
            container.DeletePart(part);
    }
}
