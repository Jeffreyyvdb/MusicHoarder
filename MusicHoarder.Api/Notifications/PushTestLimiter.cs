using System.Threading.RateLimiting;

namespace MusicHoarder.Api.Notifications;

/// <summary>
/// Bounds how fast one account can trigger test push notifications: a burst of
/// <see cref="PermitsPerMinute"/> requests, refilled every minute. Enough to verify a browser or
/// app is receiving pushes, not enough to fan out outbound push traffic in a loop. A singleton:
/// the limiter state outlives the request.
/// </summary>
public sealed class PushTestLimiter : IDisposable
{
    public const int PermitsPerMinute = 3;

    private readonly PartitionedRateLimiter<Guid> _limiter = PartitionedRateLimiter.Create<Guid, Guid>(userId =>
        RateLimitPartition.GetFixedWindowLimiter(userId, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = PermitsPerMinute,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true,
        }));

    public bool TryAcquire(Guid userId)
    {
        using var lease = _limiter.AttemptAcquire(userId, 1);
        return lease.IsAcquired;
    }

    public void Dispose() => _limiter.Dispose();
}
