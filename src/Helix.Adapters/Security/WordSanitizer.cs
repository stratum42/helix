using DocumentFormat.OpenXml.Packaging;

namespace Helix.Adapters.Security;

public static class WordSanitizer
{
    public static byte[] Sanitize(byte[] bytes)
    {
        try
        {
            using var input = new MemoryStream();
            input.Write(bytes, 0, bytes.Length);
            input.Position = 0;

            using (var document = WordprocessingDocument.Open(input, true))
            {
                var main = document.MainDocumentPart
                    ?? throw new AdapterException(AdapterFailureKind.ContentDisarm, "Word package has no main document part.");

                DeletePart(main, main.VbaProjectPart);
                foreach (var part in main.GetPartsOfType<VbaDataPart>().ToList())
                {
                    main.DeletePart(part);
                }

                foreach (var part in main.EmbeddedObjectParts.ToList())
                {
                    main.DeletePart(part);
                }

                foreach (var part in main.EmbeddedPackageParts.ToList())
                {
                    main.DeletePart(part);
                }

                RemoveActiveParts(main);
                StripExternalRelationships(document);
                StripExternalRelationships(main);
                document.Save();
            }

            input.Position = 0;
            using var verify = WordprocessingDocument.Open(input, false);
            if (verify.MainDocumentPart?.Document?.Body is null)
            {
                throw new AdapterException(AdapterFailureKind.ContentDisarm, "Sanitized Word package is not a valid document.");
            }

            return input.ToArray();
        }
        catch (AdapterException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new AdapterException(AdapterFailureKind.ContentDisarm, "Word document could not be sanitized.", ex);
        }
    }

    private static void RemoveActiveParts(OpenXmlPartContainer container)
    {
        foreach (var pair in container.Parts.ToList())
        {
            var uri = pair.OpenXmlPart.Uri.ToString();
            if (uri.Contains("vbaProject", StringComparison.OrdinalIgnoreCase)
                || uri.Contains("activeX", StringComparison.OrdinalIgnoreCase)
                || uri.Contains("ctrlProp", StringComparison.OrdinalIgnoreCase)
                || uri.Contains("oleObject", StringComparison.OrdinalIgnoreCase))
            {
                container.DeletePart(pair.OpenXmlPart);
                continue;
            }

            RemoveActiveParts(pair.OpenXmlPart);
            StripExternalRelationships(pair.OpenXmlPart);
        }
    }

    private static void StripExternalRelationships(OpenXmlPartContainer container)
    {
        foreach (var relationship in container.ExternalRelationships.ToList())
        {
            container.DeleteExternalRelationship(relationship.Id);
        }

        foreach (var relationship in container.HyperlinkRelationships.ToList())
        {
            if (relationship.IsExternal)
            {
                container.DeleteReferenceRelationship(relationship);
            }
        }
    }

    private static void DeletePart(OpenXmlPartContainer container, OpenXmlPart? part)
    {
        if (part is not null)
        {
            container.DeletePart(part);
        }
    }
}
