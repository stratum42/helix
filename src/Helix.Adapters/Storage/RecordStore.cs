using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Helix;
using Helix.Adapters.Contracts;
using ZoneTree;

namespace Helix.Adapters.Storage;

/// <summary>Metadata that binds a store to one document and configuration.</summary>
public sealed record StoreManifest(string Id, string Fingerprint, DateTimeOffset CreatedAt, bool Completed);

/// <summary>Disk-backed records for one extraction. All public operations are asynchronous.</summary>
public sealed class RecordStore : IAsyncDisposable
{
    private const int HeaderSize = 1 + sizeof(int) + 32;
    private const byte Version = 1;

    private readonly IZoneTree<string, byte[]> _tree;
    private readonly IMaintainer _maintainer;
    private readonly FileStream _lock;
    private readonly long _maxDiskBytes;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private long _logicalBytes;
    private int _disposed;

    private RecordStore(string id, string directory, IZoneTree<string, byte[]> tree, FileStream directoryLock, long maxDiskBytes)
    {
        Id = id;
        DirectoryPath = directory;
        _tree = tree;
        _lock = directoryLock;
        _maxDiskBytes = maxDiskBytes;
        _maintainer = tree.CreateMaintainer();
    }

    public string Id { get; }
    public string DirectoryPath { get; }
    public long LogicalBytes => Interlocked.Read(ref _logicalBytes);

    public static Task<RecordStore> CreateAsync(StorageSettings settings, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString("N");
        return OpenCoreAsync(settings, id, create: true, cancellationToken);
    }

    public static Task<RecordStore> OpenAsync(StorageSettings settings, string id, CancellationToken cancellationToken)
    {
        ValidateId(id);
        return OpenCoreAsync(settings, id, create: false, cancellationToken);
    }

    private static async Task<RecordStore> OpenCoreAsync(StorageSettings settings, string id, bool create, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await Task.Run(() =>
        {
            var directory = Path.Combine(Path.GetFullPath(settings.Directory), "helix-" + id);
            FileStream? directoryLock = null;
            IZoneTree<string, byte[]>? tree = null;
            try
            {
                if (create)
                    Directory.CreateDirectory(directory);
                else if (!Directory.Exists(directory))
                    throw new HelixException(HelixErrorKind.StorageFailure, $"Recovery store '{id}' does not exist.");

                directoryLock = new FileStream(Path.Combine(directory, "owner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                var root = Path.GetPathRoot(directory);
                if (create && root is not null)
                {
                    var drive = new DriveInfo(root);
                    if (drive.IsReady && drive.AvailableFreeSpace < 16L * 1024 * 1024)
                        throw new HelixException(HelixErrorKind.StorageFailure, "The storage directory has insufficient free disk space.");
                }

                tree = new ZoneTreeFactory<string, byte[]>()
                    .SetDataDirectory(Path.Combine(directory, "data"))
                    .SetWriteAheadLogDirectory(Path.Combine(directory, "wal"))
                    .SetMutableSegmentMaxItemCount(10_000)
                    .OpenOrCreate();

                var store = new RecordStore(id, directory, tree, directoryLock, settings.MaxDiskBytes);
                if (!create)
                {
                    long total = 0;
                    using var iterator = tree.CreateIterator();
                    while (iterator.Next())
                        total += iterator.CurrentValue.LongLength + iterator.CurrentKey.Length * 2L;
                    store._logicalBytes = total;
                }
                return store;
            }
            catch (Exception ex) when (ex is not HelixException and not OperationCanceledException and not OutOfMemoryException)
            {
                tree?.Dispose();
                directoryLock?.Dispose();
                throw new HelixException(HelixErrorKind.StorageFailure, "The extraction store could not be opened.", ex);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task PutAsync<T>(string key, T value, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        var record = Encode(payload);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                try
                {
                    byte[] previous = [];
                    var exists = _tree.TryGet(key, out previous);
                    var oldSize = exists ? previous.LongLength + key.Length * 2L : 0;
                    var next = _logicalBytes - oldSize + record.LongLength + key.Length * 2L;
                    if (next > _maxDiskBytes)
                        throw new HelixException(HelixErrorKind.StorageFailure,
                            $"The extraction store exceeds its disk limit of {_maxDiskBytes} bytes.");
                    _tree.Upsert(key, record);
                    Interlocked.Exchange(ref _logicalBytes, next);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new HelixException(HelixErrorKind.StorageFailure, "The extraction store could not write a record.", ex);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public Task<T?> GetAsync<T>(string key, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return Task.Run(() =>
        {
            byte[] record = [];
            if (!_tree.TryGet(key, out record))
                return default;
            return Decode(key, record, typeInfo);
        }, cancellationToken);
    }

    public Task<bool> ContainsAsync(string key, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return Task.Run(() =>
        {
            byte[] record = [];
            return _tree.TryGet(key, out record);
        }, cancellationToken);
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                byte[] previous = [];
                if (_tree.TryGet(key, out previous))
                {
                    _tree.ForceDelete(key);
                    Interlocked.Add(ref _logicalBytes, -(previous.LongLength + key.Length * 2L));
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async IAsyncEnumerable<T> ReadPrefixAsync<T>(
        string prefix,
        JsonTypeInfo<T> typeInfo,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        using var iterator = _tree.CreateIterator();
        iterator.Seek(prefix);
        while (iterator.Next())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = iterator.CurrentKey;
            if (!key.StartsWith(prefix, StringComparison.Ordinal))
                yield break;
            var value = Decode(key, iterator.CurrentValue, typeInfo);
            if (value is not null)
                yield return value;
        }
    }

    public async Task<T[]> ReadAllAsync<T>(string prefix, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default)
    {
        var result = new List<T>();
        await foreach (var item in ReadPrefixAsync(prefix, typeInfo, cancellationToken).ConfigureAwait(false))
            result.Add(item);
        return result.ToArray();
    }

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        try
        {
            await _tree.SyncWalAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new HelixException(HelixErrorKind.StorageFailure, "The extraction store could not flush its write-ahead log.", ex);
        }
    }

    public async Task DeleteStoreAsync()
    {
        await DisposeAsync().ConfigureAwait(false);
        // ZoneTree can finish a background write after dispose. Retry the delete
        // instead of failing an extraction whose result is already committed.
        for (var attempt = 1; attempt <= 8; attempt++)
        {
            var deleted = await Task.Run(() =>
            {
                if (!Directory.Exists(DirectoryPath))
                    return true;
                try
                {
                    Directory.Delete(DirectoryPath, recursive: true);
                    return true;
                }
                catch (IOException) when (attempt < 8)
                {
                    return false;
                }
                catch (UnauthorizedAccessException) when (attempt < 8)
                {
                    return false;
                }
            }).ConfigureAwait(false);
            if (deleted)
                return;
            await Task.Delay(TimeSpan.FromMilliseconds(15 * attempt)).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                List<Exception>? errors = null;
                foreach (var resource in new IDisposable[] { _maintainer, _tree, _lock })
                {
                    try { resource.Dispose(); }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        (errors ??= []).Add(ex);
                    }
                }
                if (errors is not null)
                    throw new HelixException(HelixErrorKind.StorageFailure, "The extraction store could not be closed.", new AggregateException(errors));
            }).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Lists stores that are not owned by an active extraction.</summary>
    public static Task<string[]> ListInactiveAsync(StorageSettings settings, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var root = Path.GetFullPath(settings.Directory);
            if (!Directory.Exists(root)) return Array.Empty<string>();
            var result = new List<string>();
            foreach (var directory in Directory.EnumerateDirectories(root, "helix-*"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = Path.GetFileName(directory)["helix-".Length..];
                if (!Guid.TryParseExact(id, "N", out _)) continue;
                try
                {
                    using var probe = new FileStream(Path.Combine(directory, "owner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    result.Add(id);
                }
                catch (IOException)
                {
                    // Another extraction owns this store.
                }
            }
            return result.ToArray();
        }, cancellationToken);

    public static async Task DeleteInactiveAsync(StorageSettings settings, string id, CancellationToken cancellationToken = default)
    {
        ValidateId(id);
        await Task.Run(() =>
        {
            var directory = Path.Combine(Path.GetFullPath(settings.Directory), "helix-" + id);
            if (!Directory.Exists(directory)) return;
            try
            {
                using (new FileStream(Path.Combine(directory, "owner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                }
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException ex)
            {
                throw new HelixException(HelixErrorKind.StorageFailure, $"Recovery store '{id}' is active or cannot be deleted.", ex);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public static async Task RemoveExpiredAsync(StorageSettings settings, CancellationToken cancellationToken = default)
    {
        var inactive = await ListInactiveAsync(settings, cancellationToken).ConfigureAwait(false);
        foreach (var id in inactive)
        {
            var directory = Path.Combine(Path.GetFullPath(settings.Directory), "helix-" + id);
            if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(directory) > settings.RetentionPeriod)
                await DeleteInactiveAsync(settings, id, cancellationToken).ConfigureAwait(false);
        }
    }

    private static byte[] Encode(byte[] payload)
    {
        var record = new byte[checked(HeaderSize + payload.Length)];
        record[0] = Version;
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(1, 4), payload.Length);
        SHA256.HashData(payload, record.AsSpan(5, 32));
        payload.CopyTo(record, HeaderSize);
        return record;
    }

    public static T? Decode<T>(string key, ReadOnlySpan<byte> record, JsonTypeInfo<T> typeInfo)
    {
        if (record.Length < HeaderSize || record[0] != Version)
            throw new HelixException(HelixErrorKind.StorageFailure, $"Stored record '{key}' has an invalid format.");
        var length = BinaryPrimitives.ReadInt32LittleEndian(record.Slice(1, 4));
        if (length < 0 || length != record.Length - HeaderSize)
            throw new HelixException(HelixErrorKind.StorageFailure, $"Stored record '{key}' has an invalid length.");
        var payload = record[HeaderSize..];
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(payload, hash);
        if (!CryptographicOperations.FixedTimeEquals(hash, record.Slice(5, 32)))
            throw new HelixException(HelixErrorKind.StorageFailure, $"Stored record '{key}' failed its integrity check.");
        try
        {
            return JsonSerializer.Deserialize(payload, typeInfo);
        }
        catch (JsonException ex)
        {
            throw new HelixException(HelixErrorKind.StorageFailure, $"Stored record '{key}' could not be read.", ex);
        }
    }

    private static void ValidateId(string id)
    {
        if (id is null || !Guid.TryParseExact(id, "N", out _))
            throw new HelixException(HelixErrorKind.InvalidConfiguration, "The recovery identifier is invalid.");
    }
}
