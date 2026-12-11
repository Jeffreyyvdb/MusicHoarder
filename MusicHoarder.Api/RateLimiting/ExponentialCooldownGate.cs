namespace MusicHoarder.Api.RateLimiting;

/// <summary>Details returned when a failure trips an <see cref="ExponentialCooldownGate{TKey}"/>.</summary>
public readonly record struct CooldownTrip(int ConsecutiveFailures, DateTimeOffset Until);

/// <summary>
/// Thread-safe, <see cref="Lock"/>-guarded exponential cooldown gate that counts consecutive failures per
/// <typeparamref name="TKey"/>, trips after <paramref name="failuresToTrip"/> consecutive failures, and
/// doubles the cooldown window from <paramref name="firstCooldown"/> up to <paramref name="maxCooldown"/>.
/// <para>
/// When <paramref name="resetCounterOnTrip"/> is <c>false</c>, per-key failure counts stay above the
/// threshold across cooldown expiry so a single failed probe doubles the window immediately. When
/// <paramref name="resetCounterOnTrip"/> is <c>true</c>, the key's counter resets to zero on each trip so
/// a full run of <paramref name="failuresToTrip"/> new failures is required after expiry.
/// </para>
/// </summary>
public sealed class ExponentialCooldownGate<TKey> where TKey : notnull
{
    private readonly int _failuresToTrip;
    private readonly TimeSpan _firstCooldown;
    private readonly TimeSpan _maxCooldown;
    private readonly bool _resetCounterOnTrip;

    private readonly Lock _lock = new();
    private readonly Dictionary<TKey, int> _consecutiveFailures = [];
    private TimeSpan _lastCooldown = TimeSpan.Zero;
    private DateTimeOffset _closedUntil = DateTimeOffset.MinValue;

    public ExponentialCooldownGate(
        int failuresToTrip,
        TimeSpan firstCooldown,
        TimeSpan maxCooldown,
        bool resetCounterOnTrip = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(failuresToTrip, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(firstCooldown, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCooldown, firstCooldown);

        _failuresToTrip = failuresToTrip;
        _firstCooldown = firstCooldown;
        _maxCooldown = maxCooldown;
        _resetCounterOnTrip = resetCounterOnTrip;
    }

    public bool IsClosed(DateTimeOffset now)
    {
        lock (_lock) return now < _closedUntil;
    }

    public void Answered(TKey key)
    {
        lock (_lock)
        {
            _consecutiveFailures.Remove(key);
            if (_consecutiveFailures.Count == 0)
                _lastCooldown = TimeSpan.Zero;
        }
    }

    /// <returns>Trip details when this failure trips the gate, or <c>null</c> otherwise.</returns>
    public CooldownTrip? Failed(TKey key, DateTimeOffset now, TimeSpan? retryAfter = null)
    {
        lock (_lock)
        {
            var askedToWait = ClampRetryAfter(retryAfter);

            // A request sent before the gate closed that fails afterwards is not a new run of failures,
            // though a longer Retry-After still extends the current pause.
            if (now < _closedUntil)
            {
                ExtendClosedUntil(now, askedToWait);
                return null;
            }

            var failures = _consecutiveFailures[key] = _consecutiveFailures.GetValueOrDefault(key) + 1;
            if (failures < _failuresToTrip)
            {
                ExtendClosedUntil(now, askedToWait);
                return null;
            }

            _lastCooldown = _lastCooldown == TimeSpan.Zero
                ? _firstCooldown
                : _lastCooldown.Ticks > _maxCooldown.Ticks - _lastCooldown.Ticks
                    ? _maxCooldown
                    : TimeSpan.FromTicks(_lastCooldown.Ticks * 2);

            _closedUntil = now + (askedToWait > _lastCooldown ? askedToWait : _lastCooldown);

            if (_resetCounterOnTrip)
                _consecutiveFailures.Remove(key);

            return new CooldownTrip(failures, _closedUntil);
        }
    }

    private TimeSpan ClampRetryAfter(TimeSpan? retryAfter) =>
        TimeSpan.FromTicks(Math.Clamp((retryAfter ?? TimeSpan.Zero).Ticks, 0, _maxCooldown.Ticks));

    private void ExtendClosedUntil(DateTimeOffset now, TimeSpan askedToWait)
    {
        if (askedToWait > TimeSpan.Zero && now + askedToWait > _closedUntil)
            _closedUntil = now + askedToWait;
    }
}

/// <summary>
/// Single-bucket <see cref="ExponentialCooldownGate{TKey}"/> for providers that track all failures in one
/// shared failure counter.
/// </summary>
public sealed class ExponentialCooldownGate(
    int failuresToTrip,
    TimeSpan firstCooldown,
    TimeSpan maxCooldown,
    bool resetCounterOnTrip = false)
{
    private readonly ExponentialCooldownGate<byte> _inner = new(
        failuresToTrip, firstCooldown, maxCooldown, resetCounterOnTrip);

    public bool IsClosed(DateTimeOffset now) => _inner.IsClosed(now);

    public void Answered() => _inner.Answered(0);

    /// <returns>Trip details when this failure trips the gate, or <c>null</c> otherwise.</returns>
    public CooldownTrip? Failed(DateTimeOffset now, TimeSpan? retryAfter = null) =>
        _inner.Failed(0, now, retryAfter);
}
