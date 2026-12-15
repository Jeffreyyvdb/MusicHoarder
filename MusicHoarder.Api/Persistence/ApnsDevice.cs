using System.ComponentModel.DataAnnotations;

namespace MusicHoarder.Api.Persistence;

/// <summary>Which of Apple's two push services issued a device token; a token only works on its own.</summary>
public enum ApnsEnvironment
{
    Production,

    /// <summary>The sandbox: a build run from Xcode.</summary>
    Development,
}

/// <summary>
/// What the delivery bookkeeping needs from anything a notification is sent to, so a browser's
/// subscription and an app's device token live or die by one rule (<c>PushDispatcher</c>).
/// </summary>
public interface IPushTarget
{
    long Id { get; }

    Guid UserId { get; }

    DateTime CreatedAtUtc { get; }

    DateTime? LastDeliveredAtUtc { get; set; }

    /// <summary>Consecutive failed deliveries that were not a definitive "gone"; pruned past a cap.</summary>
    int FailureCount { get; set; }
}

/// <summary>
/// The iPhone app's push registration for one account: the token Apple's push service (APNs) gave
/// this install of the app. The app is a web view, which has no Web Push, so it gets its
/// notifications this way instead of through a <see cref="WebPushSubscription"/>. Unique per
/// (account, token): an app signed in to several accounts has one token, and each account that
/// turned notifications on there gets its own row. Deleted when APNs says the token is no longer
/// valid, or when the account turns notifications off or signs out in that app.
/// </summary>
public class ApnsDevice : IPushTarget
{
    public long Id { get; set; }

    public Guid UserId { get; set; }

    /// <summary>The device token, lowercase hex.</summary>
    [MaxLength(200)]
    public required string Token { get; set; }

    /// <summary>
    /// The service the token belongs to, as the app reported it. Corrected when APNs accepts the
    /// token on the other one (a TestFlight build and an Xcode build report differently).
    /// </summary>
    public ApnsEnvironment Environment { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime? LastDeliveredAtUtc { get; set; }

    public int FailureCount { get; set; }
}
