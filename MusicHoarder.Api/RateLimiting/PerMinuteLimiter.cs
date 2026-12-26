using System.Threading.RateLimiting;

namespace MusicHoarder.Api.RateLimiting;

/// <summary>Lets each key take <paramref name="permitsPerMinute"/> permits a minute, in fixed windows, without queueing.</summary>
internal sealed class PerMinuteLimiter<TKey>(int permitsPerMinute) : IDisposable
    where TKey : notnull
{
    private readonly PartitionedRateLimiter<TKey> _limiter = PartitionedRateLimiter.Create<TKey, TKey>(key =>
        RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permitsPerMinute,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true,
        }));

    public bool TryAcquire(TKey key, int permits = 1)
    {
        using var lease = _limiter.AttemptAcquire(key, permits);
        return lease.IsAcquired;
    }

    public void Dispose() => _limiter.Dispose();
}
