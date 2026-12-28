using System.Collections.Concurrent;
using Helix;
using Helix.Adapters.Contracts;

namespace Helix.Adapters.Storage;

/// <summary>Tracks committed pages while keeping only page numbers in memory.</summary>
public sealed class PageJournal(RecordStore store)
{
    private readonly ConcurrentDictionary<int, byte> _completed = new();

    public bool IsCompleted(int page) => _completed.ContainsKey(page);

    public async Task<Page?> LoadAsync(int page, CancellationToken cancellationToken = default)
    {
        var completed = await store.ContainsAsync(StoreKeys.Stage(page, "complete"), cancellationToken).ConfigureAwait(false);
        if (!completed) return null;
        try
        {
            var value = await store.GetAsync(StoreKeys.Page(page), StoreJson.Default.Page, cancellationToken).ConfigureAwait(false);
            if (value is null || value.Number != page || value.Blocks is null)
                return null;
            _completed[page] = 0;
            return value;
        }
        catch (HelixException ex) when (ex.Kind == HelixErrorKind.StorageFailure)
        {
            return null;
        }
    }

    public async Task<bool> RestoreAsync(int page, CancellationToken cancellationToken = default)
    {
        var value = await LoadAsync(page, cancellationToken).ConfigureAwait(false);
        if (value is not null) return true;
        await InvalidateAsync(page, cancellationToken).ConfigureAwait(false);
        return false;
    }

    public async Task CommitPageAsync(Page page, CancellationToken cancellationToken = default)
    {
        await store.PutAsync(StoreKeys.Page(page.Number), page, StoreJson.Default.Page, cancellationToken).ConfigureAwait(false);
        await store.PutAsync(StoreKeys.Stage(page.Number, "extracted"), "committed", StoreJson.Default.String, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Page?> LoadExtractedAsync(int page, CancellationToken cancellationToken = default)
    {
        if (!await store.ContainsAsync(StoreKeys.Stage(page, "extracted"), cancellationToken).ConfigureAwait(false))
            return null;
        try
        {
            var value = await store.GetAsync(StoreKeys.Page(page), StoreJson.Default.Page, cancellationToken).ConfigureAwait(false);
            return value is not null && value.Number == page && value.Blocks is not null ? value : null;
        }
        catch (HelixException ex) when (ex.Kind == HelixErrorKind.StorageFailure)
        {
            return null;
        }
    }

    public async Task CompleteAsync(int page, CancellationToken cancellationToken = default)
    {
        await store.PutAsync(StoreKeys.Stage(page, "complete"), "committed", StoreJson.Default.String, cancellationToken).ConfigureAwait(false);
        _completed[page] = 0;
    }

    public async Task InvalidateAsync(int page, CancellationToken cancellationToken = default)
    {
        _completed.TryRemove(page, out _);
        await store.DeleteAsync(StoreKeys.Stage(page, "complete"), cancellationToken).ConfigureAwait(false);
    }
}
