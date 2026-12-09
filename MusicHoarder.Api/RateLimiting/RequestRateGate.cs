namespace MusicHoarder.Api.RateLimiting;

/// <summary>
/// Spaces the calls of every worker sharing one instance so that no more than the given
/// requests-per-second pass, with no bursting: each caller waits until one interval after the
/// previous caller went through. The rate is supplied per call, so a reloaded option takes effect
/// on the next request without rebuilding anything.
/// <para>
/// This is the strictly-smooth counterpart of <see cref="ReconfigurableRateLimiter"/> (a token bucket,
/// which allows a burst of up to one period's budget). Budgets are per instance: two services that
/// each hold their own gate do not share a limit, even when they read the same option.
/// </para>
/// </summary>
public sealed class RequestRateGate(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private DateTimeOffset _nextSlotUtc = DateTimeOffset.MinValue;

    /// <summary>Waits for the next free slot at <paramref name="requestsPerSecond"/> (values below 1 are treated as 1).</summary>
    public Task WaitAsync(int requestsPerSecond, CancellationToken ct) =>
        WaitAsync(MinInterval(requestsPerSecond), ct);

    /// <summary>Waits for the next free slot, one <paramref name="minInterval"/> after the previous one. For rates below one a second.</summary>
    public async Task WaitAsync(TimeSpan minInterval, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var wait = _nextSlotUtc - _time.GetUtcNow();
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, _time, ct);
            // Counted from when this caller really goes through, not from when its slot was due: a
            // delay that ends late would otherwise shorten the next caller's wait by as much.
            _nextSlotUtc = _time.GetUtcNow() + minInterval;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>The spacing between two slots at the given rate.</summary>
    internal static TimeSpan MinInterval(int requestsPerSecond) =>
        TimeSpan.FromSeconds(1.0 / Math.Max(1, requestsPerSecond));
}
