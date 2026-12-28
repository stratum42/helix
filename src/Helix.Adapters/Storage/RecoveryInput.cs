using Helix;
using Helix.Adapters.Contracts;

namespace Helix.Adapters.Storage;

public static class RecoveryInput
{
    public static async Task<(byte[] Document, PageImage[]? Images)> LoadAsync(
        StorageSettings settings, string recoveryId, CancellationToken cancellationToken)
    {
        await using var store = await RecordStore.OpenAsync(settings, recoveryId, cancellationToken).ConfigureAwait(false);
        var input = await store.GetAsync("input", StoreJson.Default.StoredInput, cancellationToken).ConfigureAwait(false)
            ?? throw new HelixException(HelixErrorKind.StorageFailure, "The recovery store does not contain the original input.");
        var images = input.Images?
            .Select(image => new PageImage { PageNumber = image.PageNumber, Bytes = image.Bytes, MediaType = image.MediaType })
            .ToArray();
        return (input.Document, images);
    }
}
