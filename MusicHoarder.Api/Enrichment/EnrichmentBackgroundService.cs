using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Enrichment;

public class EnrichmentBackgroundService(
    IServiceScopeFactory scopeFactory,
    JobManager jobManager,
    EnrichmentProgressTracker progressTracker,
    EnrichmentPipelineChannel pipelineChannel,
    IEnrichmentOrchestrator orchestrator,
    IOptions<MusicEnricherOptions> options,
    ILogger<EnrichmentBackgroundService> logger,
    BackgroundWorkStatus? status = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opts = options.Value;
        logger.LogInformation(
            "Enrichment background service started (channel-fed). WorkerConcurrency={Concurrency}",
            opts.EnrichmentWorkerConcurrency);

        // Workers always run so explicitly-enqueued songs (manual fingerprint, per-song/per-folder
        // enrich) get processed. The startup sweeps and periodic retry sweep are auto-discovery, so
        // they're gated behind AutoStartPipeline.
        Task sweepTask = Task.CompletedTask;
        if (opts.AutoStartPipeline)
        {
            await RefreshStaleStatusesAsync(stoppingToken);
            await RetryStaleStatusesAsync(stoppingToken);
            await EnqueueAlgorithmStaleSongsAsync(stoppingToken);
            await EnqueueSongsMissingProvidersAsync(stoppingToken);
            await BackfillPendingSongsAsync(stoppingToken);
            await BackfillMissingLyricsAsync(stoppingToken);
            await RecheckStaleLyricsAsync(stoppingToken);
            sweepTask = RunRetrySweepLoopAsync(stoppingToken);
        }

        var workerTasks = Enumerable.Range(0, opts.EnrichmentWorkerConcurrency)
            .Select(i => RunWorkerAsync(i, stoppingToken))
            .ToArray();

        await Task.WhenAll([sweepTask, .. workerTasks]);
    }

    /// <summary>Songs read per query by the startup sweeps that walk the library.</summary>
    private const int SweepPageSize = 1000;

    /// <summary>
    /// Recomputes summary status for non-Pending songs against the currently enabled provider set.
    /// Songs whose status would now be Pending (because a newly-enabled provider has no attempt yet)
    /// are flipped and enqueued. ProviderAttempts are kept — the orchestrator skips providers with
    /// terminal attempts, so the re-run only hits the new provider.
    ///
    /// Only songs missing an attempt from a provider that can act on them can flip to Pending, so
    /// only those are loaded with their attempts (<see cref="SongIdsMissingAnApplicableProviderAsync"/>),
    /// a page at a time. In steady state that is none, and no provider JSON is deserialized.
    /// Manually-approved (locked) songs are excluded: the orchestrator would skip them anyway, so
    /// flipping them would strand them in Pending forever.
    /// </summary>
    internal async Task RefreshStaleStatusesAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var enabled = await orchestrator.GetEnabledProviderEnumsAsync(ct).ConfigureAwait(false);

            if (enabled.Count == 0)
                return;

            var flipped = new List<int>();
            var flippedCount = 0;
            foreach (var page in (await SongIdsMissingAnApplicableProviderAsync(db, enabled, ct)).Chunk(SweepPageSize))
            {
                var toFlip = (await db.Songs
                        .IgnoreQueryFilters()
                        .AsNoTracking()
                        .Include(s => s.ProviderAttempts)
                        .Where(s => page.Contains(s.Id) && s.EnrichmentStatus != EnrichmentStatus.Pending)
                        // Again here: a song approved or deleted since its id was collected must not flip.
                        .Where(s => !s.IsManuallyApproved && s.DeletedAtUtc == null)
                        .ToListAsync(ct))
                    .Where(s => s.ComputeSummaryStatus(enabled) == EnrichmentStatus.Pending)
                    .Select(s => s.Id)
                    .ToList();
                if (toFlip.Count == 0)
                    continue;

                // And once more in the write itself, for an approval or delete made after the load:
                // Postgres re-checks this WHERE against the row's latest version, waiting for one still
                // in flight. Saving the loaded rows would write Pending over it.
                flippedCount += await db.Songs
                    .IgnoreQueryFilters()
                    .Where(s => toFlip.Contains(s.Id) && !s.IsManuallyApproved && s.DeletedAtUtc == null)
                    .ExecuteUpdateAsync(u => u
                        .SetProperty(s => s.EnrichmentStatus, EnrichmentStatus.Pending)
                        .SetProperty(s => s.EnrichmentError, (string?)null), ct);
                flipped.AddRange(toFlip);
            }

            if (flippedCount > 0)
            {
                // A song that lost the race above is enqueued too; the orchestrator skips it as locked.
                pipelineChannel.EnqueueRange(flipped);
                logger.LogInformation(
                    "Refresh sweep flipped {Count} songs to Pending after provider-set change",
                    flippedCount);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to refresh stale enrichment statuses on startup");
        }
    }

    /// <summary>
    /// Gives a newly-added provider a turn against existing songs: enqueues every enrichable song
    /// that is missing an attempt from a currently-enabled provider that can act on it — including
    /// songs already <see cref="EnrichmentStatus.Matched"/>, which the refresh sweep leaves alone.
    /// Status is NOT flipped; <see cref="IEnrichmentOrchestrator.ProcessSongAsync"/> runs only the
    /// providers without a terminal attempt and re-evaluates consensus, so a song's status changes
    /// only if the new provider wins. Idempotent: once every such provider has an attempt, the song
    /// is no longer selected, so subsequent restarts enqueue nothing.
    /// </summary>
    internal async Task EnqueueSongsMissingProvidersAsync(CancellationToken ct)
    {
        try
        {
            var enabled = await orchestrator.GetEnabledProviderEnumsAsync(ct).ConfigureAwait(false);
            if (enabled.Count == 0)
                return;

            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

            var ids = await SongIdsMissingAnApplicableProviderAsync(db, enabled, ct);

            if (ids.Count > 0)
            {
                var queued = pipelineChannel.EnqueueRange(ids);
                logger.LogInformation(
                    "Enqueued {Queued} of {Count} songs missing an enabled provider (new-provider backfill)",
                    queued, ids.Count);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to enqueue songs missing an enabled provider on startup");
        }
    }

    /// <summary>
    /// Ids of the enrichable songs with no attempt yet from an enabled provider that can act on them.
    /// The query only narrows to songs missing an attempt from some enabled provider, which is most
    /// of the library: a community tracker handles its allowlisted artists alone and records nothing
    /// on any other song. So each page is checked against
    /// <see cref="IEnrichmentOrchestrator.GetApplicableProvidersAsync"/> on rows that carry only
    /// <see cref="IEnrichmentProvider.CanHandleColumns"/>.
    /// </summary>
    private async Task<List<int>> SongIdsMissingAnApplicableProviderAsync(
        MusicHoarderDbContext db, IReadOnlySet<EnrichmentProvider> enabled, CancellationToken ct)
    {
        var columns = IEnrichmentProvider.CanHandleColumns.With(nameof(SongMetadata.Id));
        var missing = new List<int>();
        var afterId = 0;
        while (true)
        {
            var page = await db.Songs
                .IgnoreQueryFilters()
                .WhereMissingEnabledProvider(enabled)
                .Where(s => s.Id > afterId)
                .OrderBy(s => s.Id)
                .Take(SweepPageSize)
                .WithOnly(db, columns)
                .ToListAsync(ct);
            if (page.Count == 0)
                return missing;
            afterId = page[^1].Id;

            var pageIds = page.Select(s => s.Id).ToList();
            var attempted = (await db.SongProviderAttempts
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(a => pageIds.Contains(a.SongId) && enabled.Contains(a.Provider))
                    .Select(a => new { a.SongId, a.Provider })
                    .ToListAsync(ct))
                .ToLookup(a => a.SongId, a => a.Provider);

            foreach (var song in page)
            {
                var applicable = await orchestrator.GetApplicableProvidersAsync(song, ct).ConfigureAwait(false);
                // Against the sweep's own snapshot of enabled providers, which the queries above used.
                if (applicable.Where(enabled.Contains).Except(attempted[song.Id]).Any())
                    missing.Add(song.Id);
            }
        }
    }

    /// <summary>
    /// Opt-in: when <see cref="MusicEnricherOptions.RetryNeedsReviewOnStartup"/> or
    /// <see cref="MusicEnricherOptions.RetryFailedOnStartup"/> is set, reset matching
    /// rows back to Pending (clearing ProviderAttempts so every enabled provider
    /// retries from scratch) and enqueue them.
    /// </summary>
    internal async Task RetryStaleStatusesAsync(CancellationToken ct)
    {
        var opts = options.Value;
        if (!opts.RetryNeedsReviewOnStartup && !opts.RetryFailedOnStartup)
            return;

        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

            var statusesToRetry = new List<EnrichmentStatus>();
            if (opts.RetryNeedsReviewOnStartup) statusesToRetry.Add(EnrichmentStatus.NeedsReview);
            if (opts.RetryFailedOnStartup) statusesToRetry.Add(EnrichmentStatus.Failed);

            var reset = await ResetUnderLockAsync(
                db,
                db.Songs
                    .IgnoreQueryFilters()
                    .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic)
                    .Where(s => !s.IsManuallyApproved)
                    .Where(s => statusesToRetry.Contains(s.EnrichmentStatus)),
                ct);
            if (reset.Count == 0)
                return;

            pipelineChannel.EnqueueRange(reset);
            logger.LogInformation(
                "Retry sweep reset {Count} songs to Pending (RetryNeedsReview={NR}, RetryFailed={F})",
                reset.Count, opts.RetryNeedsReviewOnStartup, opts.RetryFailedOnStartup);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to retry stale enrichment statuses on startup");
        }
    }

    /// <summary>
    /// Generic re-process-on-algorithm-change: when <see cref="EnrichmentAlgorithm.CurrentVersion"/> is
    /// bumped, re-enrich the rows left in <see cref="EnrichmentStatus.NeedsReview"/> or
    /// <see cref="EnrichmentStatus.Failed"/> under an older version so a matching/scoring improvement
    /// automatically heals the stuck backlog. Resets them (clearing ProviderAttempts so every enabled
    /// provider re-runs under the new logic) and enqueues them; the orchestrator stamps the new version
    /// on the terminal verdict, so this fires <b>once per bump</b>, not on every restart.
    /// <para>
    /// Excludes synthetic, manually-approved (locked), and demo rows — the demo tenant's curated data
    /// must never be re-enriched (see WellKnownUsers.DemoId). Matched/Done rows are left untouched
    /// (no churn); a "wrong" Matched row is surfaced separately by the LLM grade-outdated flow.
    /// </para>
    /// </summary>
    internal async Task EnqueueAlgorithmStaleSongsAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

            var reset = await ResetUnderLockAsync(
                db,
                db.Songs
                    .IgnoreQueryFilters()
                    .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic)
                    .ExcludingDemoTenant()
                    .Where(s => !s.IsManuallyApproved)
                    .Where(s => s.EnrichmentStatus == EnrichmentStatus.NeedsReview
                        || s.EnrichmentStatus == EnrichmentStatus.Failed)
                    .Where(s => s.LastEnrichmentAlgorithmVersion < EnrichmentAlgorithm.CurrentVersion),
                ct);
            if (reset.Count == 0)
                return;

            pipelineChannel.EnqueueRange(reset);
            logger.LogInformation(
                "Algorithm-version sweep reset {Count} review/failed songs to Pending for re-enrichment (algorithm v{Version})",
                reset.Count, EnrichmentAlgorithm.CurrentVersion);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to enqueue algorithm-stale songs on startup");
        }
    }

    /// <summary>
    /// Resets the enrichment of the songs <paramref name="due"/> selects, a page at a time, and returns the ids
    /// it reset. Each page is read again under its row locks, so a song approved or deleted since its id was
    /// collected is no longer due and keeps its state; saving a copy loaded before the approval would write
    /// Pending over it and leave the song locked, which the orchestrator skips forever.
    /// </summary>
    private static async Task<List<int>> ResetUnderLockAsync(
        MusicHoarderDbContext db, IQueryable<SongMetadata> due, CancellationToken ct)
    {
        var reset = new List<int>();
        var ids = await due.OrderBy(s => s.Id).Select(s => s.Id).ToListAsync(ct);
        foreach (var page in ids.Chunk(SweepPageSize))
        {
            reset.AddRange(await db.WithSongsLockedAsync(page, async () =>
            {
                db.ChangeTracker.Clear();
                var songs = await due
                    .Include(s => s.ProviderAttempts)
                    .Where(s => page.Contains(s.Id))
                    .ToListAsync(ct);
                foreach (var song in songs)
                    song.ResetEnrichment(restoreOriginal: false);
                await db.SaveChangesAsync(ct);
                return songs.Select(s => s.Id).ToList();
            }, ct));
        }

        return reset;
    }

    internal async Task BackfillPendingSongsAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

            var pending = await db.Songs
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(s => !s.IsSynthetic)
                .WhereReadyForEnrichment()
                .OrderBy(s => s.Id)
                .Select(s => new { s.Id, s.SourcePath })
                .ToListAsync(ct);

            if (pending.Count > 0)
            {
                // Explicitly-acquired tracks (download staging root) take the fast lane so a restart
                // never buries a fresh import behind a library-sized backfill (the fingerprint stage
                // applies the same priority for its live enqueues).
                var downloadPrefix = Scanner.FingerprintBackgroundService.DownloadRootPrefix(options.Value);
                var priorityIds = downloadPrefix is null
                    ? []
                    : pending.Where(s => s.SourcePath.StartsWith(downloadPrefix, StringComparison.Ordinal))
                        .Select(s => s.Id).ToList();
                var queuedPriority = pipelineChannel.EnqueueRangePriority(priorityIds);
                var queued = pipelineChannel.EnqueueRange(pending.Select(s => s.Id).Except(priorityIds));
                logger.LogInformation(
                    "Backfilled {Queued} of {Count} pending songs into enrichment channel ({Priority} priority)",
                    queued + queuedPriority, pending.Count, queuedPriority);
            }

            var retryIds = await EnrichmentQueries.RetryableSongIdsAsync(
                db, orchestrator, DateTime.UtcNow, ignoreQueryFilters: true, ct, SweepPageSize);

            if (retryIds.Count > 0)
            {
                var queued = pipelineChannel.EnqueueRange(retryIds);
                logger.LogInformation("Backfilled {Queued} of {Count} retryable songs into enrichment channel", queued, retryIds.Count);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to backfill pending/retryable songs on startup");
        }
    }

    internal async Task SweepRetryableSongsAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var retryIds = await EnrichmentQueries.RetryableSongIdsAsync(
            db, orchestrator, DateTime.UtcNow, ignoreQueryFilters: true, ct, SweepPageSize);

        if (retryIds.Count > 0)
        {
            var queued = pipelineChannel.EnqueueRange(retryIds);
            if (queued > 0)
                logger.LogInformation(
                    "Retry sweep enqueued {Queued} retryable songs ({Waiting} waiting in the enrichment queue)",
                    queued, pipelineChannel.Waiting);
        }
    }

    private async Task RunRetrySweepLoopAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(options.Value.EnrichmentRetrySweepIntervalSeconds);

        status?.Idle(BackgroundJobIds.EnrichmentRetries, DateTime.UtcNow + interval);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, ct);

                status?.Working(BackgroundJobIds.EnrichmentRetries);
                await SweepRetryableSongsAsync(ct);
                await BackfillMissingLyricsAsync(ct);
                await RecheckStaleLyricsAsync(ct);
                status?.Idle(BackgroundJobIds.EnrichmentRetries, DateTime.UtcNow + interval);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Retry sweep failed");
                status?.Failing(BackgroundJobIds.EnrichmentRetries, ex, DateTime.UtcNow + interval);
            }
        }
    }

    /// <summary>
    /// Heals songs stranded at <see cref="LyricsStatus.NotFetched"/> despite being eligible: the inline
    /// LRCLIB fetch only fires on the run that flips a song to Matched, so an interrupted fetch — or a song
    /// that matched before a lyrics-matching fix shipped — never gets another attempt. Re-fetches lyrics for
    /// a bounded batch (gentle on the free LRCLIB service); the orchestrator re-queues a re-tag for any song
    /// that was already built, which the builder's auto-poll then picks up.
    /// </summary>
    internal async Task BackfillMissingLyricsAsync(CancellationToken ct)
    {
        var opts = options.Value;
        if (!opts.EnableLyricsBackfillSweep)
            return;

        try
        {
            List<int> ids;
            using (var scope = scopeFactory.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
                ids = await db.Songs
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .WhereReadyForLyricsFetch()
                    .OrderBy(s => s.Id)
                    .Take(opts.LyricsBackfillBatchSize)
                    .Select(s => s.Id)
                    .ToListAsync(ct);
            }

            if (ids.Count == 0)
                return;

            var fetched = 0;
            using var gate = new SemaphoreSlim(opts.LyricsBackfillConcurrency);
            await Task.WhenAll(ids.Select(async id =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    if (await orchestrator.FetchLyricsForSongAsync(id, ct))
                        Interlocked.Increment(ref fetched);
                }
                finally
                {
                    gate.Release();
                }
            }));

            logger.LogInformation(
                "Lyrics backfill sweep fetched lyrics for {Fetched}/{Total} stranded songs",
                fetched, ids.Count);

            // Already-built songs that just got lyrics were re-queued for an in-place re-tag inside the
            // orchestrator; wake the builder once (not per song) so the destination files pick them up.
            if (fetched > 0)
                jobManager.TryStartJobUnlessPaused(JobType.Build, out _);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Lyrics backfill sweep failed");
        }
    }

    private sealed record DueLyricsRecheck(int Id, bool BypassCooldown);

    /// <summary>
    /// Re-queries LRCLIB for songs whose lyrics resolved to something a later query could improve —
    /// <see cref="LyricsStatus.NotFound"/>, <see cref="LyricsStatus.Failed"/>, or unsynced-only. LRCLIB
    /// is community-contributed and keeps growing, but nothing else in the pipeline ever asks a second
    /// time, so a song that got no LRC on the day it was enriched would never get one. Each song carries
    /// its own exponentially-backing-off schedule, and the batch cap keeps the speculative traffic well
    /// under the first-time fetches above.
    /// </summary>
    internal async Task RecheckStaleLyricsAsync(CancellationToken ct)
    {
        var opts = options.Value;
        if (!opts.EnableLyricsRecheckSweep)
            return;

        try
        {
            List<DueLyricsRecheck> candidates;
            using (var scope = scopeFactory.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
                var query = db.Songs.IgnoreQueryFilters().AsNoTracking();
                DateTime? sourcesChangedAt = null;
                var registry = scope.ServiceProvider.GetService<IProviderRegistry>();
                if (registry is not null)
                {
                    var providers = await registry.GetEnabledAsync(
                        ProviderCategory.Lyrics, scope.ServiceProvider.GetServices<ILyricsProvider>(), p => p.ModuleId, ct);
                    if (providers.Count == 0)
                        return;
                    sourcesChangedAt = await registry.GetLatestChangeAsync(providers.Select(p => p.ModuleId), ct);
                    if (!providers.Any(p => p.SupportsSyncedLyrics))
                        query = query.WhereMissingPlainLyrics();
                }

                var now = DateTime.UtcNow;
                candidates = await query.WhereReadyForLyricsRecheck(now, sourcesChangedAt)
                    // Never-checked songs (null schedule) first, then the longest-overdue, so nothing
                    // starves behind a growing backlog.
                    .OrderBy(s => s.LyricsNextRecheckAfterUtc)
                    .ThenBy(s => s.Id)
                    .Take(opts.LyricsRecheckBatchSize)
                    .Select(s => new DueLyricsRecheck(s.Id, s.LyricsNextRecheckAfterUtc > now))
                    .ToListAsync(ct);
            }

            if (candidates.Count == 0)
                return;

            var upgraded = 0;
            using var gate = new SemaphoreSlim(opts.LyricsBackfillConcurrency);
            await Task.WhenAll(candidates.Select(async candidate =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    if (await orchestrator.RecheckLyricsForSongAsync(candidate.Id, candidate.BypassCooldown, ct))
                        Interlocked.Increment(ref upgraded);
                }
                finally
                {
                    gate.Release();
                }
            }));

            logger.LogInformation(
                "Lyrics re-check sweep upgraded {Upgraded}/{Total} songs against LRCLIB",
                upgraded, candidates.Count);

            if (upgraded > 0)
                jobManager.TryStartJobUnlessPaused(JobType.Build, out _);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Lyrics re-check sweep failed");
        }
    }

    private async Task RunWorkerAsync(int workerId, CancellationToken ct)
    {
        logger.LogDebug("Enrichment worker {WorkerId} started", workerId);

        await foreach (var songId in pipelineChannel.ReadAllPrioritizedAsync(ct))
        {
            // The finally decrements the in-flight count exactly once per dequeued item (even on the
            // cancel/pause break paths) so the channel can end the enrich cycle when work drains.
            try
            {
                if (ct.IsCancellationRequested)
                    break;

                if (jobManager.IsStepPaused(JobType.Enrich))
                {
                    await WaitUntilResumedAsync(ct);
                    if (ct.IsCancellationRequested)
                        break;
                }

                var outcome = await orchestrator.ProcessSongAsync(songId, ct);

                switch (outcome)
                {
                    case EnrichmentOutcome.Matched:
                        progressTracker.IncrementEnriched();
                        // Don't trigger a build per matched song — the build is kicked once per
                        // enrichment cycle when the channel drains (EnrichmentPipelineChannel
                        // .MarkProcessed/ResetCycle -> TriggerBuild), and that single run's batch
                        // loop sweeps up every matched song. A per-song TryStartJob caused a build-run
                        // storm: a build that finds no new work completes in milliseconds and flips
                        // the Build step back out of Running, so the "no-op while running" guard
                        // almost never held and each match restarted a full run, churning the DB.
                        // Manual single-song enrich still chains its own build in the endpoint, and
                        // auto-poll picks up anything left when AutoStartPipeline is on.
                        break;
                    case EnrichmentOutcome.NeedsReview:
                        progressTracker.IncrementNeedsReview();
                        break;
                    case EnrichmentOutcome.Failed:
                        progressTracker.IncrementFailed();
                        break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Enrichment worker {WorkerId} failed processing song {SongId}",
                    workerId, songId);
                progressTracker.IncrementFailed();
            }
            finally
            {
                pipelineChannel.MarkProcessed(songId);
            }
        }

        logger.LogDebug("Enrichment worker {WorkerId} stopped", workerId);
    }

    private async Task WaitUntilResumedAsync(CancellationToken ct)
    {
        while (jobManager.IsStepPaused(JobType.Enrich) && !ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }
}
