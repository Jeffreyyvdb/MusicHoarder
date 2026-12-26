using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Pipeline;

namespace MusicHoarder.Api.Scanner;

public class FingerprintBackgroundService(
    IServiceScopeFactory scopeFactory,
    JobManager jobManager,
    FingerprintProgressTracker progressTracker,
    IFpcalcService fpcalcService,
    IDuplicateDetectionService duplicateDetectionService,
    EnrichmentPipelineChannel enrichmentChannel,
    IDirectoryAvailability directoryAvailability,
    IOptions<MusicEnricherOptions> options,
    ILogger<FingerprintBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan MissingFileRetry = TimeSpan.FromHours(1);

    // Songs whose file was gone when fpcalc got to them. They are left out for a while instead of being
    // marked failed: a dropped share looks the same as a deleted file, and a stored failure is only
    // retried when the file changes.
    private readonly HashSet<int> _missing = [];
    private DateTime _missingSinceUtc;

    // "Stop all" ends the run but pauses nothing. The next one waits for a trigger: a person, a scan or a download.
    private bool _stopped;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opts = options.Value;
        logger.LogInformation(
            "Fingerprint background service started. Concurrency={Concurrency}, BatchSize={BatchSize}",
            opts.FingerprintConcurrency,
            opts.FingerprintBatchSize);

        while (!stoppingToken.IsCancellationRequested)
        {
            Guid jobId;
            CancellationToken jobToken;
            int pendingCount;

            // Fingerprinting reads the source files via fpcalc; if the source is offline we'd
            // just mark every track permanently-failed. Idle-wait until it's reachable again.
            var sourceAvailable = directoryAvailability.Current.SourceAvailable;

            if (jobManager.FingerprintTriggers.TryRead(out var manualJobId))
            {
                jobId = manualJobId;
                jobToken = jobManager.GetCancellationToken(JobType.Fingerprint);
                _missing.Clear();
                _stopped = false;
                if (!sourceAvailable)
                {
                    logger.LogWarning("Fingerprint {JobId} skipped — source directory is offline", jobId);
                    jobManager.SignalComplete(JobType.Fingerprint, jobId, cancelled: true);
                    continue;
                }
                pendingCount = await CountPendingAsync(stoppingToken);
            }
            else
            {
                if (!sourceAvailable)
                {
                    if (!await BackgroundDelay.DelayAsync(TimeSpan.FromSeconds(opts.FingerprintIdleDelaySeconds), stoppingToken)) break;
                    continue;
                }

                // Manual mode: don't auto-discover pending work — wait for an explicit trigger.
                if (!opts.AutoStartPipeline || _stopped)
                {
                    var manualTrigger = jobManager.FingerprintTriggers.WaitToReadAsync(stoppingToken).AsTask();
                    var manualDelay = Task.Delay(TimeSpan.FromSeconds(opts.FingerprintIdleDelaySeconds), stoppingToken);
                    await Task.WhenAny(manualTrigger, manualDelay);
                    continue;
                }

                pendingCount = await CountPendingAsync(stoppingToken);

                if (pendingCount == 0)
                {
                    var triggerTask = jobManager.FingerprintTriggers.WaitToReadAsync(stoppingToken).AsTask();
                    var delayTask = Task.Delay(TimeSpan.FromSeconds(opts.FingerprintIdleDelaySeconds), stoppingToken);
                    await Task.WhenAny(triggerTask, delayTask);
                    continue;
                }

                jobId = Guid.NewGuid();
                if (!jobManager.TryRegisterAutoJob(JobType.Fingerprint, jobId, out jobToken))
                {
                    await Task.Delay(TimeSpan.FromSeconds(opts.FingerprintIdleDelaySeconds), stoppingToken);
                    continue;
                }
            }

            var runStarted = false;
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, jobToken);
            var ct = linkedCts.Token;

            try
            {
                progressTracker.StartRun(jobId, pendingCount);
                runStarted = true;

                logger.LogInformation(
                    "Starting fingerprint run {RunId} with {PendingCount} pending tracks",
                    jobId, pendingCount);

                while (!ct.IsCancellationRequested)
                {
                    var processed = await ProcessNextBatchAsync(jobId, ct);
                    if (processed == 0) break;
                }

                progressTracker.CompleteRun(jobId);
                var wasCancelled = ct.IsCancellationRequested && !stoppingToken.IsCancellationRequested;

                if (!wasCancelled)
                {
                    try
                    {
                        logger.LogInformation("Running duplicate detection after fingerprint run {RunId}", jobId);
                        await duplicateDetectionService.DetectDuplicatesAsync(stoppingToken);
                    }
                    catch (Exception dedupEx) when (dedupEx is not OperationCanceledException)
                    {
                        logger.LogWarning(dedupEx, "Duplicate detection failed after fingerprint run {RunId}", jobId);
                    }
                }

                _stopped = wasCancelled && !jobManager.IsStepPaused(JobType.Fingerprint);
                jobManager.SignalComplete(JobType.Fingerprint, jobId, wasCancelled);

                if (wasCancelled)
                    logger.LogInformation("Fingerprint run {RunId} cancelled via cancel endpoint", jobId);
                else
                    logger.LogInformation("Fingerprint run {RunId} complete", jobId);
            }
            // ct links the job's token to app shutdown: a cancel or pause landing mid-batch throws from
            // whatever the batch was awaiting, and that is the user's cancel, not a failed run.
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (runStarted) progressTracker.CompleteRun(jobId);
                _stopped = !jobManager.IsStepPaused(JobType.Fingerprint);
                jobManager.SignalComplete(JobType.Fingerprint, jobId, cancelled: true);
                if (stoppingToken.IsCancellationRequested)
                    logger.LogInformation("Fingerprint run {RunId} stopped with application", jobId);
                else
                    logger.LogInformation("Fingerprint run {RunId} cancelled mid-batch", jobId);
            }
            catch (Exception ex)
            {
                if (runStarted) progressTracker.CompleteRun(jobId);
                jobManager.SignalFailed(JobType.Fingerprint, jobId);
                logger.LogError(ex, "Fingerprint run {RunId} failed", jobId);
                await Task.Delay(TimeSpan.FromSeconds(opts.FingerprintIdleDelaySeconds), stoppingToken);
            }
        }
    }

    internal async Task<int> ProcessNextBatchAsync(Guid runId, CancellationToken ct)
    {
        var opts = options.Value;

        if (!(await directoryAvailability.ProbeNowAsync(ct)).SourceAvailable)
        {
            logger.LogWarning("Fingerprint {RunId} stopped: the source directory went offline", runId);
            return 0;
        }

        // AudioPath is the file fpcalc reads: the source, or the destination copy once the staged
        // source was released. SourcePath stays alongside because the priority lanes key on it.
        List<(int Id, string SourcePath, string? AudioPath)> batch;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            // Background service: bypass the per-user query filter. Skip synthetic (demo) rows
            // because they have no real file to fingerprint.
            var query = WithoutMissing(WherePending(db.Songs.IgnoreQueryFilters().AsNoTracking()));

            // Explicitly-acquired tracks (the download staging root) jump the queue: a fresh import
            // must not fingerprint behind a whole-library backlog. Ordering by Id alone put new
            // downloads LAST — they have the highest ids by definition.
            var downloadPrefix = DownloadRootPrefix(opts);
            var ordered = downloadPrefix is null
                ? query.OrderBy(s => s.Id)
                : query.OrderByDescending(s => s.SourcePath.StartsWith(downloadPrefix)).ThenBy(s => s.Id);

            batch = await ordered
                .Take(opts.FingerprintBatchSize)
                .Select(s => new { s.Id, s.SourcePath, s.DestinationPath, s.PreviousDestinationPath, s.SourceReleasedAtUtc })
                .ToListAsync(ct)
                .ContinueWith(t => t.Result
                    .Select(s => (s.Id, s.SourcePath, s.SourceReleasedAtUtc != null
                        ? s.DestinationPath ?? s.PreviousDestinationPath
                        : s.SourcePath))
                    .ToList(), ct);
        }

        if (batch.Count == 0) return 0;

        var results = new List<(int Id, FpcalcOutcome Outcome)>();
        var resultsLock = new Lock();

        // MaxDegreeOfParallelism already caps in-flight fpcalc invocations to FingerprintConcurrency,
        // so no additional SemaphoreSlim gate is needed.
        await Parallel.ForEachAsync(
            batch,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = opts.FingerprintConcurrency,
                CancellationToken = ct
            },
            async (item, token) =>
            {
                var outcome = item.AudioPath is null
                    ? FpcalcOutcome.Failure("released source has no destination copy to fingerprint")
                    : await fpcalcService.GetFingerprintAsync(item.AudioPath, ct: token);
                lock (resultsLock)
                {
                    results.Add((item.Id, outcome));
                }
            });

        // Read after the whole batch, so a share that dropped during it is seen for every failure.
        var audioPathById = batch.ToDictionary(b => b.Id, b => b.AudioPath);
        var missingIds = results
            .Where(r => r.Outcome.Result is null && audioPathById[r.Id] is { } path && !File.Exists(path))
            .Select(r => r.Id)
            .ToHashSet();
        if (missingIds.Count > 0)
        {
            if (_missing.Count == 0) _missingSinceUtc = DateTime.UtcNow;
            _missing.UnionWith(missingIds);
            logger.LogWarning(
                "Fingerprint {RunId}: {Count} file(s) could not be found; trying them again later", runId, missingIds.Count);
        }

        using var scope2 = scopeFactory.CreateScope();
        var db2 = scope2.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var ids = results.Select(r => r.Id).ToList();
        var songs = await db2.Songs
            .IgnoreQueryFilters()
            .Where(s => ids.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, ct);

        foreach (var (id, outcome) in results)
        {
            if (!songs.TryGetValue(id, out var song)) continue;

            if (outcome.Result is { } result)
            {
                song.Fingerprint = result.Fingerprint;
                song.DurationSeconds = result.DurationSeconds;
                song.ClearFingerprintFailure();
                progressTracker.IncrementFingerprinted();
            }
            else if (missingIds.Contains(id))
            {
                progressTracker.IncrementFailed();
            }
            else
            {
                song.MarkFingerprintFailed(outcome.FailureReason);
                progressTracker.IncrementFailed();
                logger.LogWarning("fpcalc failed for song {Id} ({Path}): {Reason}",
                    id, song.SourcePath, outcome.FailureReason);
            }
        }

        await db2.SaveChangesAsync(ct);

        // Download-staged songs take the enrichment fast lane too — same reasoning as the batch
        // ordering above: an explicit acquisition should not enrich behind a backfill sweep.
        var pathById = batch.ToDictionary(b => b.Id, b => b.SourcePath);
        var enqueuePrefix = DownloadRootPrefix(opts);
        var fingerprintedIds = results
            .Where(r => r.Outcome.Result is not null)
            .Select(r => r.Id)
            .ToList();
        // An upgrade's provisional row is fingerprinted for the merge sweep only, which then deletes it.
        if (fingerprintedIds.Count > 0)
        {
            // Not cancellable: the fingerprints above are committed, so these songs are no longer pending,
            // and if a cancel skipped the enqueue only the startup backfill in auto mode would find them.
            var provisionalIds = await db2.Songs
                .IgnoreQueryFilters()
                .Where(s => fingerprintedIds.Contains(s.Id))
                .OnlyUpgradeProvisionals(db2.UpgradeRequests.IgnoreQueryFilters())
                .Select(s => s.Id)
                .ToListAsync(CancellationToken.None);
            fingerprintedIds = fingerprintedIds.Except(provisionalIds).ToList();
        }
        if (fingerprintedIds.Count > 0)
        {
            var priorityIds = enqueuePrefix is null
                ? []
                : fingerprintedIds.Where(id => pathById[id].StartsWith(enqueuePrefix, StringComparison.Ordinal)).ToList();
            enrichmentChannel.EnqueueRangePriority(priorityIds);
            enrichmentChannel.EnqueueRange(fingerprintedIds.Except(priorityIds));
            logger.LogDebug(
                "Enqueued {Count} fingerprinted songs for enrichment ({Priority} priority)",
                fingerprintedIds.Count, priorityIds.Count);
        }

        var state = progressTracker.GetCurrent();
        if (state is { Processed: var processed })
        {
            logger.LogInformation(
                "Fingerprint {RunId}: {Processed}/{Total} processed",
                runId, processed, state.TotalTracks);
        }

        return batch.Count;
    }

    /// <summary>Idle delay that returns false if the app is shutting down.</summary>
    /// <summary>
    /// The download staging root as a <see cref="SongMetadata.SourcePath"/> prefix (forward
    /// slashes, trailing separator so "…/downloads-other" never matches), or null when unset.
    /// </summary>
    internal static string? DownloadRootPrefix(MusicEnricherOptions opts)
    {
        if (string.IsNullOrWhiteSpace(opts.DownloadDirectory))
            return null;
        var normalized = opts.DownloadDirectory.Replace('\\', '/').TrimEnd('/');
        return normalized.Length == 0 ? null : normalized + "/";
    }

    private async Task<int> CountPendingAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        return await WithoutMissing(WherePending(db.Songs.IgnoreQueryFilters().AsNoTracking())).CountAsync(ct);
    }

    private IQueryable<SongMetadata> WithoutMissing(IQueryable<SongMetadata> songs)
    {
        if (_missing.Count > 0 && DateTime.UtcNow - _missingSinceUtc > MissingFileRetry)
            _missing.Clear();
        if (_missing.Count == 0)
            return songs;
        var missing = _missing.ToArray();
        return songs.Where(s => !missing.Contains(s.Id));
    }

    /// <summary>
    /// The songs the sweep fingerprints: live, real files with no fingerprint, minus those fpcalc
    /// already failed on while the file had its current size and mtime (persisted, so a restart does
    /// not retry them; a changed file is retried).
    /// </summary>
    internal static IQueryable<SongMetadata> WherePending(IQueryable<SongMetadata> songs) =>
        songs
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic)
            .Where(s => s.Fingerprint == null || s.Fingerprint == string.Empty)
            .Where(s => s.FingerprintError == null
                || s.FingerprintFailedFileSizeBytes != s.FileSizeBytes
                || s.FingerprintFailedLastModifiedUtc != s.LastModifiedUtc);
}
