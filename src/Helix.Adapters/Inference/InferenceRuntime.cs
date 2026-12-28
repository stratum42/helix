using System.Collections.Concurrent;
using System.Net;
using Helix;
using Helix.Adapters.Storage;

namespace Helix.Adapters.Inference;

/// <summary>
/// Long-lived owner of HTTP clients and circuit breakers shared by concurrent extractions.
/// Circuit state is keyed by endpoint URL, model, and a hash of the credentials.
/// </summary>
public sealed class InferenceRuntime : IAsyncDisposable, IDisposable
{
    private readonly ConcurrentDictionary<EndpointKey, EndpointSlot> _slots = new();
    private int _disposed;

    public InferenceRuntime()
    {
    }

    /// <summary>Creates an invocation-scoped session bound to this runtime.</summary>
    public InferenceSession CreateSession(
        HelixConfiguration config,
        RecordStore? store,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(config);
        return new InferenceSession(this, config, store, cancellationToken);
    }

    /// <summary>Returns circuit states and recent failure counts for every known endpoint.</summary>
    public InferenceHealthSnapshot GetHealth()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var endpoints = new List<EndpointHealth>(_slots.Count);
        var recent = 0;
        foreach (var pair in _slots)
        {
            var snapshot = pair.Value.Circuit.Snapshot();
            recent += snapshot.RecentFailures;
            endpoints.Add(new EndpointHealth(
                pair.Key.Url,
                pair.Key.Model,
                InferencePolicy.Fingerprint(pair.Key.CredentialHash),
                snapshot.State,
                snapshot.ConsecutiveFailures,
                snapshot.RecentFailures,
                snapshot.OpenUntil));
        }

        endpoints.Sort(static (left, right) =>
        {
            var url = string.CompareOrdinal(left.Url, right.Url);
            return url != 0 ? url : string.CompareOrdinal(left.Model, right.Model);
        });
        return new InferenceHealthSnapshot(DateTimeOffset.UtcNow, recent, endpoints);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await Task.Run(DisposeSlots).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        DisposeSlots();
    }

    internal EndpointSlot GetOrCreateSlot(EndpointKey key, ResilienceSettings resilience)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _slots.GetOrAdd(key, static (created, settings) => new EndpointSlot(created, settings), resilience);
    }

    private void DisposeSlots()
    {
        List<Exception>? errors = null;
        foreach (var slot in _slots.Values)
        {
            try { slot.Dispose(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                (errors ??= []).Add(ex);
            }
        }
        _slots.Clear();
        if (errors is not null)
            throw new AggregateException(errors);
    }
}

internal sealed class EndpointSlot : IDisposable
{
    private int _disposed;

    public EndpointSlot(EndpointKey key, ResilienceSettings resilience)
    {
        Key = key;
        Http = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.All
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        Circuit = new CircuitBreaker(resilience.CircuitFailureThreshold, resilience.CircuitOpenDuration);
    }

    public EndpointKey Key { get; }
    public HttpClient Http { get; }
    public CircuitBreaker Circuit { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        Http.Dispose();
    }
}
