using System.Collections.Concurrent;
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
    public const int MaxConcurrentDeliveries = 8;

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

        if (settings.IsLastFmConnected && settings.IsListenBrainzConnected)
        {
            await Task.WhenAll(
                SendLastFmNowPlayingAsync(item, settings.LastFmSessionKey!, ct),
                SendListenBrainzNowPlayingAsync(item, settings.EffectiveListenBrainzBaseUrl, settings.ListenBrainzToken!, ct));
        }
        else if (settings.IsLastFmConnected)
        {
            await SendLastFmNowPlayingAsync(item, settings.LastFmSessionKey!, ct);
        }
        else if (settings.IsListenBrainzConnected)
        {
            await SendListenBrainzNowPlayingAsync(item, settings.EffectiveListenBrainzBaseUrl, settings.ListenBrainzToken!, ct);
        }
    }

    private async Task SendLastFmNowPlayingAsync(NowPlayingWorkItem item, string sessionKey, CancellationToken ct)
    {
        try
        {
            var outcome = await lastFm.UpdateNowPlayingAsync(sessionKey, item.Track, ct);
            if (outcome.Kind != ScrobbleDeliveryOutcomeKind.Delivered)
                logger.LogDebug("Last.fm Now Playing failed for user {UserId}: {Error}", item.UserId, outcome.ErrorMessage);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Last.fm Now Playing threw for user {UserId}", item.UserId);
        }
    }

    private async Task SendListenBrainzNowPlayingAsync(
        NowPlayingWorkItem item, string baseUrl, string token, CancellationToken ct)
    {
        try
        {
            var outcome = await listenBrainz.UpdateNowPlayingAsync(baseUrl, token, item.Track, ct);
            if (outcome.Kind != ScrobbleDeliveryOutcomeKind.Delivered)
                logger.LogDebug("ListenBrainz Now Playing failed for user {UserId}: {Error}", item.UserId, outcome.ErrorMessage);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "ListenBrainz Now Playing threw for user {UserId}", item.UserId);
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

        var deliverableItems = new List<ScrobbleOutboxItem>(dueItems.Count);
        var hasImmediateUpdates = false;

        foreach (var item in dueItems)
        {
            var settings = settingsByUser.GetValueOrDefault(item.UserId);
            if (settings is null)
            {
                item.Status = ScrobbleDeliveryStatus.Cancelled;
                item.SetError("Provider disconnected.");
                hasImmediateUpdates = true;
                continue;
            }

            if (item.Provider == ScrobbleProvider.LastFm)
            {
                if (!settings.IsLastFmConnected)
                {
                    item.Status = ScrobbleDeliveryStatus.Cancelled;
                    item.SetError("Last.fm disconnected.");
                    hasImmediateUpdates = true;
                    continue;
                }
                deliverableItems.Add(item);
            }
            else if (item.Provider == ScrobbleProvider.ListenBrainz)
            {
                if (!settings.IsListenBrainzConnected)
                {
                    item.Status = ScrobbleDeliveryStatus.Cancelled;
                    item.SetError("ListenBrainz disconnected.");
                    hasImmediateUpdates = true;
                    continue;
                }
                deliverableItems.Add(item);
            }
            else
            {
                item.Status = ScrobbleDeliveryStatus.Failed;
                item.SetError($"Unknown provider: {item.Provider}");
                hasImmediateUpdates = true;
            }
        }

        var completedOutcomes = new ConcurrentBag<(ScrobbleOutboxItem Item, ScrobbleDeliveryOutcome Outcome)>();
        var cancelled = false;

        if (deliverableItems.Count > 0)
        {
            var groups = deliverableItems
                .GroupBy(i => (i.UserId, i.Provider))
                .Select(g => new DeliveryGroup(g.Key.Provider, settingsByUser[g.Key.UserId], g.ToList()))
                .ToList();

            using var semaphore = new SemaphoreSlim(MaxConcurrentDeliveries);
            var deliveryTasks = groups
                .Select(group => DeliverGroupAsync(group, semaphore, completedOutcomes, ct))
                .ToList();

            try
            {
                await Task.WhenAll(deliveryTasks);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cancelled = true;
            }
        }

        foreach (var (item, outcome) in completedOutcomes)
            ApplyOutcome(item, outcome, nowUtc);

        if (hasImmediateUpdates || !completedOutcomes.IsEmpty)
        {
            // Persist already-delivered outcomes even if cancellation fired mid-batch so they are never re-sent.
            // An account deleted meanwhile took its rows along, and the other accounts' must still be saved.
            await db.SaveSkippingVanishedRowsAsync(CancellationToken.None);
        }

        if (cancelled)
            ct.ThrowIfCancellationRequested();

        return dueItems.Count;
    }

    private async Task DeliverGroupAsync(
        DeliveryGroup group,
        SemaphoreSlim semaphore,
        ConcurrentBag<(ScrobbleOutboxItem Item, ScrobbleDeliveryOutcome Outcome)> completedOutcomes,
        CancellationToken ct)
    {
        await semaphore.WaitAsync(ct);
        try
        {
            var maxChunkSize = group.Provider == ScrobbleProvider.LastFm
                ? LastFmScrobbleClient.MaxBatchSize
                : group.Items.Count;

            for (var offset = 0; offset < group.Items.Count; offset += maxChunkSize)
            {
                ct.ThrowIfCancellationRequested();
                var count = Math.Min(maxChunkSize, group.Items.Count - offset);
                var chunk = group.Items.GetRange(offset, count);

                var outcome = await SendChunkAsync(group, chunk, ct);
                if (chunk.Count > 1 && outcome.Kind == ScrobbleDeliveryOutcomeKind.PermanentFailure)
                {
                    // Fall back to per-item delivery so one malformed track cannot permanently fail valid ones.
                    foreach (var item in chunk)
                    {
                        ct.ThrowIfCancellationRequested();
                        var itemOutcome = await SendChunkAsync(group, [item], ct);
                        completedOutcomes.Add((item, itemOutcome));
                    }
                }
                else
                {
                    foreach (var item in chunk)
                        completedOutcomes.Add((item, outcome));
                }
            }
        }
        finally
        {
            semaphore.Release();
        }
    }

    /// <summary>A client that throws counts as a failed attempt, so one bad group cannot hold up the rest.</summary>
    private async Task<ScrobbleDeliveryOutcome> SendChunkAsync(
        DeliveryGroup group, IReadOnlyList<ScrobbleOutboxItem> chunk, CancellationToken ct)
    {
        var submissions = new List<ScrobbleSubmission>(chunk.Count);
        foreach (var item in chunk)
            submissions.Add(new ScrobbleSubmission(ScrobbleTrackPayload.From(item), item.PlayedAtUtc));

        try
        {
            return group.Provider == ScrobbleProvider.LastFm
                ? await lastFm.ScrobbleBatchAsync(group.Settings.LastFmSessionKey!, submissions, ct)
                : await listenBrainz.ScrobbleBatchAsync(
                    group.Settings.EffectiveListenBrainzBaseUrl, group.Settings.ListenBrainzToken!, submissions, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Scrobble batch of {Count} item(s) ({Provider}) starting at {OutboxId} could not be sent",
                chunk.Count, group.Provider, chunk[0].Id);
            return ScrobbleDeliveryOutcome.Transient("Unexpected delivery error.");
        }
    }

    private void ApplyOutcome(ScrobbleOutboxItem item, ScrobbleDeliveryOutcome outcome, DateTime nowUtc)
    {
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

    private sealed record DeliveryGroup(
        ScrobbleProvider Provider,
        UserScrobbleSettings Settings,
        List<ScrobbleOutboxItem> Items);
}
