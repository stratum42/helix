using System.Runtime.CompilerServices;
using Helix;

namespace Helix;

/// <summary>
/// A completed extraction whose results are read from disk-backed storage.
/// Dispose the handle to release the storage.
/// </summary>
public sealed class HelixExtraction : IAsyncDisposable
{
    private readonly Adapters.Storage.RecordStore _store;
    private readonly bool _retain;
    private int _disposed;

    public HelixExtraction(Adapters.Storage.RecordStore store, string format, int pageCount, bool retain)
    {
        _store = store;
        _retain = retain;
        Format = format;
        PageCount = pageCount;
    }

    public string Id => _store.Id;
    public string Format { get; }
    public int PageCount { get; }

    public IAsyncEnumerable<Page> ReadPagesAsync(CancellationToken cancellationToken = default) =>
        Read("page/", Adapters.Storage.StoreJson.Default.Page, cancellationToken);

    public IAsyncEnumerable<EmbeddingUnit> ReadEmbeddingsAsync(CancellationToken cancellationToken = default) =>
        Flatten("units/", Adapters.Storage.StoreJson.Default.EmbeddingUnitArray, cancellationToken);

    public IAsyncEnumerable<Lexeme> ReadLexemesAsync(CancellationToken cancellationToken = default) =>
        Flatten("lexemes/", Adapters.Storage.StoreJson.Default.LexemeArray, cancellationToken);

    public IAsyncEnumerable<Trigram> ReadTrigramsAsync(CancellationToken cancellationToken = default) =>
        Flatten("trigrams/", Adapters.Storage.StoreJson.Default.TrigramArray, cancellationToken);

    public IAsyncEnumerable<InferenceTelemetry> ReadInferenceTelemetryAsync(CancellationToken cancellationToken = default) =>
        Read("telemetry/", Adapters.Storage.StoreJson.Default.InferenceTelemetry, cancellationToken);

    public IAsyncEnumerable<RecoveryEvent> ReadRecoveryEventsAsync(CancellationToken cancellationToken = default) =>
        Read("recovery/", Adapters.Storage.StoreJson.Default.RecoveryEvent, cancellationToken);

    public Task<Page?> ReadPageAsync(int pageNumber, CancellationToken cancellationToken = default) =>
        _store.GetAsync(Adapters.Storage.StoreKeys.Page(pageNumber), Adapters.Storage.StoreJson.Default.Page, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_retain)
            await _store.DisposeAsync().ConfigureAwait(false);
        else
            await _store.DeleteStoreAsync().ConfigureAwait(false);
    }

    private IAsyncEnumerable<T> Read<T>(
        string prefix, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _store.ReadPrefixAsync(prefix, typeInfo, cancellationToken);
    }

    private async IAsyncEnumerable<T> Flatten<T>(
        string prefix,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T[]> typeInfo,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var group in Read(prefix, typeInfo, cancellationToken).ConfigureAwait(false))
        {
            foreach (var item in group)
                yield return item;
        }
    }
}
