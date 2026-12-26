using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Notifications;

public enum PushOutcome
{
    Delivered,

    /// <summary>The push service says the subscription or device no longer exists: delete it.</summary>
    Gone,

    /// <summary>Anything else: a transient failure, a rejected token, a rate limit.</summary>
    Failed,
}

/// <summary>
/// One notification for one account, before any channel has shaped it. The feature that raises it
/// decides who gets it and what it says; <see cref="IPushDispatcher"/> decides how it travels.
/// </summary>
/// <param name="Type">What kind it is (<c>chat</c>, <c>release</c>, <c>test</c>), for the receiving side.</param>
/// <param name="UserId">The account it is for: a browser or app signed in to several accounts gets each one's.</param>
/// <param name="Url">The in-app path a tap opens.</param>
/// <param name="Tag">Notifications with one tag replace each other on the device.</param>
/// <param name="TimeToLive">How long a push service keeps it for a device that is offline.</param>
public sealed record PushNotification(
    string Type,
    Guid UserId,
    string Title,
    string Body,
    string Url,
    string Tag,
    TimeSpan TimeToLive,
    bool Urgent)
{
    /// <summary>The account's unread total, for the app icon badge.</summary>
    public int? Badge { get; init; }

    public Guid? ConversationId { get; init; }

    public long? MessageId { get; init; }

    /// <summary>
    /// Kept out of the iPhone app, which has no page for it: it offers no Chats
    /// (<c>frontend/src/lib/native/ios-limits.ts</c>).
    /// </summary>
    public bool BrowsersOnly { get; init; }

    /// <summary>What the iPhone app shows instead of <see cref="Body"/>, where that names something the app leaves out.</summary>
    public string? AppBody { get; init; }

    /// <summary>Where a tap goes in the iPhone app, where <see cref="Url"/> is a page the app leaves out.</summary>
    public string? AppUrl { get; init; }

    public PushNotification ForApp() => this with { Body = AppBody ?? Body, Url = AppUrl ?? Url };
}

/// <summary>
/// What a browser's service worker receives and turns into the notification
/// (<c>frontend/src/service-worker/index.ts</c> reads these names).
/// </summary>
public sealed record WebPushPayload(
    string Type,
    Guid UserId,
    string Title,
    string Body,
    string Url,
    string Tag,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Badge,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ConversationId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? MessageId);

/// <param name="Targets">The browsers and apps the account has notifications on in.</param>
public readonly record struct PushDispatchResult(int Targets, int Delivered);

public interface IPushDispatcher
{
    /// <summary>
    /// Which of these accounts a <see cref="PushNotification.BrowsersOnly"/> notification could reach
    /// at all, so a caller can skip the work of composing one for the rest.
    /// </summary>
    Task<HashSet<Guid>> ReachableInBrowsersAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct);

    /// <summary>Send it to every browser and app of its account that takes it, and settle each one's bookkeeping.</summary>
    Task<PushDispatchResult> SendAsync(PushNotification notification, CancellationToken ct);
}

/// <summary>
/// The one way a notification leaves the server: to every Web Push subscription (browsers) and
/// every APNs device (the iPhone app) of an account. It also owns what a delivery's outcome does
/// to its target, so a subscription or device lives or dies alike whichever feature pushed last.
/// Sends nothing while <see cref="WebPushOptions.Enabled"/> is off, and leaves the app's devices
/// alone (neither sent to nor counted as failing) while APNs is not configured.
/// </summary>
public sealed class PushDispatcher(
    MusicHoarderDbContext db,
    IWebPushSender web,
    IApnsSender apns,
    IOptions<WebPushOptions> options,
    IOptions<ApnsOptions> apnsOptions,
    TimeProvider time) : IPushDispatcher
{
    /// <summary>Deliveries that fail without the push service saying "gone" before a target is dropped.</summary>
    internal const int MaxConsecutiveFailures = 20;

    /// <summary>Maximum Web Push subscriptions kept and dispatched per account.</summary>
    internal const int MaxSubscriptionsPerUser = 20;

    /// <summary>Maximum APNs devices kept and dispatched per account.</summary>
    internal const int MaxDevicesPerUser = 20;

    // Callers run outside any request as often as inside one, so every read names its account
    // explicitly instead of leaning on the context's per-user filter.
    public async Task<HashSet<Guid>> ReachableInBrowsersAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct)
    {
        if (!options.Value.Enabled || userIds.Count == 0) return [];

        return (await db.WebPushSubscriptions.IgnoreQueryFilters()
            .Where(s => userIds.Contains(s.UserId))
            .Select(s => s.UserId).Distinct().ToListAsync(ct)).ToHashSet();
    }

    public async Task<PushDispatchResult> SendAsync(PushNotification notification, CancellationToken ct)
    {
        if (!options.Value.Enabled) return default;

        var subscriptions = await db.WebPushSubscriptions.IgnoreQueryFilters()
            .Where(s => s.UserId == notification.UserId)
            .OrderByDescending(s => s.LastDeliveredAtUtc ?? s.CreatedAtUtc)
            .ThenByDescending(s => s.Id)
            .Take(MaxSubscriptionsPerUser)
            .ToListAsync(ct);
        List<ApnsDevice> devices = apnsOptions.Value.IsConfigured && !notification.BrowsersOnly
            ? await db.ApnsDevices.IgnoreQueryFilters()
                .Where(d => d.UserId == notification.UserId)
                .OrderByDescending(d => d.LastDeliveredAtUtc ?? d.CreatedAtUtc)
                .ThenByDescending(d => d.Id)
                .Take(MaxDevicesPerUser)
                .ToListAsync(ct)
            : [];
        if (subscriptions.Count == 0 && devices.Count == 0) return default;

        var delivered = 0;
        if (subscriptions.Count > 0)
        {
            var message = new WebPushMessage(
                new WebPushPayload(
                    notification.Type, notification.UserId, notification.Title, notification.Body,
                    notification.Url, notification.Tag, notification.Badge, notification.ConversationId, notification.MessageId),
                notification.TimeToLive,
                notification.Urgent,
                // A burst of messages in one conversation to a phone that is offline arrives as one.
                notification.ConversationId is { } conversationId ? WebPushTopic.For("c", conversationId) : null);
            foreach (var subscription in subscriptions)
            {
                var outcome = await web.SendAsync(subscription.Endpoint, subscription.P256dh, subscription.Auth, message, ct);
                if (Settle(subscription, outcome)) delivered++;
            }
        }

        foreach (var device in devices)
        {
            var result = await apns.SendAsync(device.Token, device.Environment, notification.ForApp(), ct);
            device.Environment = result.Environment;
            if (Settle(device, result.Outcome)) delivered++;
        }

        await SaveOutcomesAsync(ct);
        return new(subscriptions.Count + devices.Count, delivered);
    }

    // A browser may unsubscribe while its push is on the way. Its row is then gone, which is what the
    // others' bookkeeping must not be lost over.
    private async Task SaveOutcomesAsync(CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateConcurrencyException ex) when (ex.Entries.Count > 0)
            {
                foreach (var entry in ex.Entries) entry.State = EntityState.Detached;
            }
        }
    }

    private bool Settle(IPushTarget target, PushOutcome outcome)
    {
        switch (outcome)
        {
            case PushOutcome.Delivered:
                target.LastDeliveredAtUtc = time.GetUtcNow().UtcDateTime;
                target.FailureCount = 0;
                return true;
            case PushOutcome.Gone:
                db.Remove(target);
                return false;
            default:
                if (++target.FailureCount >= MaxConsecutiveFailures) db.Remove(target);
                return false;
        }
    }
}
