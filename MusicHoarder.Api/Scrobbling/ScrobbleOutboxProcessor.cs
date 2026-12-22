using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Scrobbling;

/// <summary>
/// Delivers pending <see cref="ScrobbleOutboxItem"/> rows to Last.fm and ListenBrainz with
/// exponential backoff on transient failures, and handles best-effort Now Playing updates.
/// </summary>
public sealed class ScrobbleOutboxProcessor(
    MusicHoarderDbContext db,
    ILastFmScrobbleClient lastFm,
    IListenBrainzScrobbleClient listenBrainz,
    ILogger<ScrobbleOutboxProcessor> logger)
{
    public const int MaxAttempts = 12;
    public const int DefaultBatchSize = 50;

    private static readonly TimeSpan BaseBackoff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(60);

    /// <summary>
    /// Computes exponential backoff: 30s, 60s, 120s, ... capped at 60 minutes, honoring a larger
    /// provider <c>Retry-After</c> hint when supplied.
    /// </summary>
    public static TimeSpan ComputeBackoff(int attemptCount, TimeSpan? retryAfter = null)
    {
        var exponent = Math.Clamp(attemptCount - 1, 0, 10);
        var seconds = BaseBackoff.TotalSeconds * (1 << exponent);
        var backoff = TimeSpan.FromSeconds(Math.Min(seconds, MaxBackoff.TotalSeconds));
        if (retryAfter is { } hint && hint > backoff)
            return hint > MaxBackoff ? MaxBackoff : hint;
        return backoff;
    }

    /// <summary>
    /// Dispatches a single best-effort Now Playing update to every connected provider for the user
    /// when <see cref="UserScrobbleSettings.SendNowPlaying"/> is enabled. Never throws on provider errors.
    /// </summary>
    public async Task ProcessNowPlayingAsync(NowPlayingWorkItem item, CancellationToken ct)
    {
        var settings = await db.UserScrobbleSettings
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.OwnerUserId == item.UserId, ct);

        if (settings is null || !settings.SendNowPlaying || !settings.HasAnyProvider)
            return;

        if (settings.IsLastFmConnected)
        {
            var outcome = await lastFm.UpdateNowPlayingAsync(settings.LastFmSessionKey!, item.Track, ct);
            if (outcome.Kind != ScrobbleDeliveryOutcomeKind.Delivered)
                logger.LogDebug("Last.fm Now Playing failed for user {UserId}: {Error}", item.UserId, outcome.ErrorMessage);
        }

        if (settings.IsListenBrainzConnected)
        {
            var outcome = await listenBrainz.UpdateNowPlayingAsync(
                settings.EffectiveListenBrainzBaseUrl, settings.ListenBrainzToken!, item.Track, ct);
            if (outcome.Kind != ScrobbleDeliveryOutcomeKind.Delivered)
                logger.LogDebug("ListenBrainz Now Playing failed for user {UserId}: {Error}", item.UserId, outcome.ErrorMessage);
        }
    }

    /// <summary>
    /// Processes up to <paramref name="batchSize"/> due pending outbox items as of <paramref name="nowUtc"/>.
    /// Returns the number of items processed.
    /// </summary>
    public async Task<int> ProcessDueBatchAsync(DateTime nowUtc, int batchSize = DefaultBatchSize, CancellationToken ct = default)
    {
        var dueItems = await db.ScrobbleOutboxItems
            .IgnoreQueryFilters()
            .Where(i => i.Status == ScrobbleDeliveryStatus.Pending && i.NextAttemptAtUtc <= nowUtc)
            .OrderBy(i => i.PlayedAtUtc)
            .ThenBy(i => i.Id)
            .Take(batchSize)
            .ToListAsync(ct);

        if (dueItems.Count == 0)
            return 0;

        var userIds = dueItems.Select(i => i.UserId).Distinct().ToList();
        var settingsByUser = await db.UserScrobbleSettings
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => userIds.Contains(s.OwnerUserId))
            .ToDictionaryAsync(s => s.OwnerUserId, ct);

        foreach (var item in dueItems)
        {
            ct.ThrowIfCancellationRequested();
            await DeliverAsync(item, settingsByUser.GetValueOrDefault(item.UserId), nowUtc, ct);
            // Per item: a later failure must not undo, and so re-send, what was already delivered.
            await db.SaveChangesAsync(ct);
        }

        return dueItems.Count;
    }

    private async Task DeliverAsync(
        ScrobbleOutboxItem item, UserScrobbleSettings? settings, DateTime nowUtc, CancellationToken ct)
    {
        if (settings is null)
        {
            item.Status = ScrobbleDeliveryStatus.Cancelled;
            item.SetError("Provider disconnected.");
            return;
        }

        ScrobbleDeliveryOutcome outcome;
        var payload = ScrobbleTrackPayload.From(item);

        if (item.Provider == ScrobbleProvider.LastFm)
        {
            if (!settings.IsLastFmConnected)
            {
                item.Status = ScrobbleDeliveryStatus.Cancelled;
                item.SetError("Last.fm disconnected.");
                return;
            }
            outcome = await SendAsync(item, () => lastFm.ScrobbleAsync(settings.LastFmSessionKey!, payload, item.PlayedAtUtc, ct), ct);
        }
        else if (item.Provider == ScrobbleProvider.ListenBrainz)
        {
            if (!settings.IsListenBrainzConnected)
            {
                item.Status = ScrobbleDeliveryStatus.Cancelled;
                item.SetError("ListenBrainz disconnected.");
                return;
            }
            outcome = await SendAsync(item, () => listenBrainz.ScrobbleAsync(
                settings.EffectiveListenBrainzBaseUrl, settings.ListenBrainzToken!, payload, item.PlayedAtUtc, ct), ct);
        }
        else
        {
            item.Status = ScrobbleDeliveryStatus.Failed;
            item.SetError($"Unknown provider: {item.Provider}");
            return;
        }

        item.AttemptCount++;

        switch (outcome.Kind)
        {
            case ScrobbleDeliveryOutcomeKind.Delivered:
                item.Status = ScrobbleDeliveryStatus.Delivered;
                item.DeliveredAtUtc = nowUtc;
                item.LastError = null;
                break;

            case ScrobbleDeliveryOutcomeKind.TransientFailure:
                item.SetError(outcome.ErrorMessage ?? "Transient delivery error.");
                if (item.AttemptCount >= MaxAttempts)
                {
                    item.Status = ScrobbleDeliveryStatus.Failed;
                    logger.LogWarning(
                        "Scrobble {OutboxId} ({Provider}) permanently failed after {Attempts} attempts: {Error}",
                        item.Id, item.Provider, item.AttemptCount, item.LastError);
                }
                else
                {
                    var backoff = ComputeBackoff(item.AttemptCount, outcome.RetryAfter);
                    item.NextAttemptAtUtc = nowUtc + backoff;
                    logger.LogInformation(
                        "Scrobble {OutboxId} ({Provider}) retry {Attempt}/{Max} scheduled in {DelaySeconds}s: {Error}",
                        item.Id, item.Provider, item.AttemptCount, MaxAttempts, (int)backoff.TotalSeconds, item.LastError);
                }
                break;

            case ScrobbleDeliveryOutcomeKind.PermanentFailure:
                item.Status = ScrobbleDeliveryStatus.Failed;
                item.SetError(outcome.ErrorMessage ?? "Permanent delivery error.");
                logger.LogWarning(
                    "Scrobble {OutboxId} ({Provider}) permanently rejected: {Error}",
                    item.Id, item.Provider, item.LastError);
                break;
        }
    }

    /// <summary>A client that throws counts as a failed attempt, so one bad row cannot hold up the rest.</summary>
    private async Task<ScrobbleDeliveryOutcome> SendAsync(
        ScrobbleOutboxItem item, Func<Task<ScrobbleDeliveryOutcome>> send, CancellationToken ct)
    {
        try
        {
            return await send();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Scrobble {OutboxId} ({Provider}) could not be sent", item.Id, item.Provider);
            return ScrobbleDeliveryOutcome.Transient("Unexpected delivery error.");
        }
    }
}
