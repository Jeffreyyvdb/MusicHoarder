using MusicHoarder.Api.RateLimiting;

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

    private readonly PerMinuteLimiter<Guid> _limiter = new(PermitsPerMinute);

    public bool TryAcquire(Guid userId)
        => _limiter.TryAcquire(userId);

    public void Dispose() => _limiter.Dispose();
}
