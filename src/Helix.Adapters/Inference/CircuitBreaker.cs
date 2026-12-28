using Helix;
using Helix.Adapters.Contracts;

namespace Helix.Adapters.Inference;

internal readonly record struct CircuitSnapshot(
    CircuitState State,
    int ConsecutiveFailures,
    int RecentFailures,
    DateTimeOffset? OpenUntil);

internal sealed class CircuitBreaker
{
    private readonly object _gate = new();
    private readonly int _threshold;
    private readonly TimeSpan _openDuration;
    private readonly Queue<long> _recentFailures = new();
    private readonly Func<CircuitBreaker, CircuitState>[] _refresh;
    private readonly Func<CircuitBreaker, bool>[] _admit;
    private CircuitState _state = CircuitState.Closed;
    private int _consecutiveFailures;
    private bool _probeInFlight;
    private long _openedAt;

    public CircuitBreaker(int threshold, TimeSpan openDuration)
    {
        _threshold = Math.Max(1, threshold);
        _openDuration = openDuration <= TimeSpan.Zero ? TimeSpan.FromSeconds(30) : openDuration;
        _refresh =
        [
            static breaker => breaker._state,
            static breaker => breaker.RefreshOpen(),
            static breaker => breaker._state
        ];
        _admit =
        [
            static _ => true,
            static _ => false,
            static breaker => breaker.AdmitHalfOpen()
        ];
    }

    public CircuitState State
    {
        get
        {
            lock (_gate)
            {
                RefreshUnlocked();
                return _state;
            }
        }
    }

    public CircuitSnapshot Snapshot()
    {
        lock (_gate)
        {
            RefreshUnlocked();
            PruneRecentUnlocked(Environment.TickCount64);
            DateTimeOffset? openUntil = null;
            if (_state == CircuitState.Open)
            {
                var elapsed = TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - _openedAt));
                var remaining = _openDuration - elapsed;
                if (remaining < TimeSpan.Zero)
                    remaining = TimeSpan.Zero;
                openUntil = DateTimeOffset.UtcNow + remaining;
            }
            return new CircuitSnapshot(_state, _consecutiveFailures, _recentFailures.Count, openUntil);
        }
    }

    public CircuitState Enter()
    {
        lock (_gate)
        {
            RefreshUnlocked();
            var admitted = _admit[(int)_state](this);
            if (!admitted)
            {
                throw new HelixException(
                    HelixErrorKind.CircuitOpen,
                    "The inference endpoint circuit is open.");
            }
            return _state;
        }
    }

    public void Succeed()
    {
        lock (_gate)
        {
            _consecutiveFailures = 0;
            _probeInFlight = false;
            _state = CircuitState.Closed;
        }
    }

    public void Fail()
    {
        lock (_gate)
        {
            var now = Environment.TickCount64;
            _recentFailures.Enqueue(now);
            PruneRecentUnlocked(now);
            _consecutiveFailures++;
            _probeInFlight = false;
            var open = _state == CircuitState.HalfOpen || _consecutiveFailures >= _threshold;
            if (open)
            {
                _state = CircuitState.Open;
                _openedAt = now;
            }
        }
    }

    public void AbandonProbe()
    {
        lock (_gate)
        {
            if (_state != CircuitState.HalfOpen || !_probeInFlight)
                return;
            _probeInFlight = false;
            _state = CircuitState.Open;
            _openedAt = Environment.TickCount64;
        }
    }

    private void RefreshUnlocked() => _refresh[(int)_state](this);

    private CircuitState RefreshOpen()
    {
        var elapsed = Environment.TickCount64 - _openedAt;
        if (elapsed >= _openDuration.TotalMilliseconds)
        {
            _state = CircuitState.HalfOpen;
            _probeInFlight = false;
        }
        return _state;
    }

    private bool AdmitHalfOpen()
    {
        if (_probeInFlight)
            return false;
        _probeInFlight = true;
        return true;
    }

    private void PruneRecentUnlocked(long now)
    {
        var window = (long)InferencePolicy.RecentFailureWindow.TotalMilliseconds;
        while (_recentFailures.Count > 0 && now - _recentFailures.Peek() > window)
            _recentFailures.Dequeue();
    }
}
