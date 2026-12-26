using MusicHoarder.Api.BackgroundWork;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Settings;
using MusicHoarder.Api.Pipeline;
using Microsoft.EntityFrameworkCore;

namespace MusicHoarder.Api.Library;

public class LibraryBuilderBackgroundService(
    IServiceScopeFactory scopeFactory,
    JobManager jobManager,
    LibraryBuilderProgressTracker progressTracker,
    IDirectoryAvailability directoryAvailability,
    IOptions<MusicEnricherOptions> options,
    ILogger<LibraryBuilderBackgroundService> logger) : BackgroundService
{
    // Last time the split-album self-heal ran (either at a run start or from the idle sweep).
    // MinValue so the first idle poll after boot heals immediately — that's what picks up albums
    // that were split by builds pre-dating the safeguard.
    private DateTime _lastHealUtc = DateTime.MinValue;

    // The settings the built files were last renamed for. Null until the first check of this process.
    private (TrackFileNameFormat Format, DateTime? SavedAtUtc)? _renamedFor;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opts = options.Value;
        logger.LogInformation(
            "Library builder background service started. BatchSize={BatchSize}, Concurrency={Concurrency}",
            opts.LibraryBuilderBatchSize,
            opts.LibraryBuilderWorkerConcurrency);

        await ReportSharedDestinationPathsAsync(stoppingToken);

        // "Stop all" ends the run but pauses nothing. The next one waits for a trigger.
        var stopped = false;

        while (!stoppingToken.IsCancellationRequested)
        {
            Guid jobId;
            CancellationToken jobToken;

            // The builder copies from source and writes to destination, so it needs both
            // reachable. When offline (e.g. travelling away from the home NAS) idle-wait
            // instead of failing every track.
            var directoriesAvailable = directoryAvailability.Current.CanBuild(opts.StorageMode);

            // 1. Check for a manual trigger from the HTTP endpoint first.
            if (jobManager.BuildTriggers.TryRead(out var manualJobId))
            {
                jobId = manualJobId;
                jobToken = jobManager.GetCancellationToken(JobType.Build);
                stopped = false;
                if (!directoriesAvailable)
                {
                    logger.LogWarning("Library build {JobId} skipped — source/destination directory is offline", jobId);
                    jobManager.SignalComplete(JobType.Build, jobId, cancelled: true);
                    continue;
                }
            }
            else
            {
                if (!directoriesAvailable)
                {
                    if (!await BackgroundDelay.DelayAsync(TimeSpan.FromSeconds(opts.LibraryBuilderIdleDelaySeconds), stoppingToken))
                        break;
                    continue;
                }

                // Manual mode: don't auto-discover pending work — wait for an explicit trigger.
                if (!opts.AutoStartPipeline || stopped)
                {
                    await BackgroundDelay.WaitForTriggerAsync(
                        jobManager.BuildTriggers, TimeSpan.FromSeconds(opts.LibraryBuilderIdleDelaySeconds), stoppingToken);
                    continue;
                }

                // 2. Auto-poll: check if there is pending work.
                var pendingCount = await CountPendingAsync(stoppingToken);

                if (pendingCount == 0 && !await RenamesDueAsync(stoppingToken))
                {
                    // Fully built, nothing pending — the run-start heal below would never be
                    // reached, so legacy split albums (all rows Done) would persist forever.
                    // Sweep for them here, at most once per interval; any re-queued rows make the
                    // next pending poll non-zero and the normal auto-job flow builds them.
                    if (await TryIdleHealAsync(opts, stoppingToken))
                        continue;

                    // Idle: wait for a manual trigger or the idle delay, whichever comes first.
                    await BackgroundDelay.WaitForTriggerAsync(
                        jobManager.BuildTriggers, TimeSpan.FromSeconds(opts.LibraryBuilderIdleDelaySeconds), stoppingToken);
                    continue;
                }

                // Try to acquire the global job lock before starting an auto-triggered cycle.
                jobId = Guid.NewGuid();
                if (!jobManager.TryRegisterAutoJob(JobType.Build, jobId, out jobToken))
                {
                    await Task.Delay(TimeSpan.FromSeconds(opts.LibraryBuilderIdleDelaySeconds), stoppingToken);
                    continue;
                }
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, jobToken);
            var ct = linkedCts.Token;

            try
            {
                progressTracker.StartRun(jobId);

                logger.LogInformation("Starting library build run {RunId}", jobId);

                // Before any build: until then a build could take the name of a file whose move was cut off,
                // or a name that a file in the old format is about to give up. A failure ends the run.
                await RecoverRenamesAsync(ct);
                if (await RenamesDueAsync(ct))
                    await RenameFilesAsync(ct);

                // Credit repair first: a repaired album artist moves the song into another logical
                // album, so the split heal below must see it this pass or the moved row is corrected —
                // and re-tagged — a second time next run.
                await RepairArtistCreditsAsync(opts, ct);

                // Split-album safeguard: converge every logical album on one persisted identity
                // BEFORE any batch elects per-folder, so cross-folder splits are pulled into one
                // folder and stale Done siblings are re-queued into this very run.
                await HealSplitAlbumsAsync(opts, ct);

                // Discrete-artist safeguard: backfill missing Artists credits BEFORE the batch so
                // this run's tag writes already carry the per-artist ARTISTS frames.
                await HealArtistCreditsAsync(opts, ct);

                while (!ct.IsCancellationRequested)
                {
                    using var scope = scopeFactory.CreateScope();
                    var builder = scope.ServiceProvider.GetRequiredService<ILibraryBuilderService>();

                    var result = await builder.ProcessNextBatchAsync(jobId, ct);
                    if (result.TotalTracks == 0) break;

                    progressTracker.AddTotal(result.TotalTracks);
                    for (var i = 0; i < result.Done; i++) progressTracker.IncrementBuilt();
                    for (var i = 0; i < result.Failed; i++) progressTracker.IncrementFailed();
                }

                // Again, for the files this run rebuilt under their old name and the names it gave up.
                if (!ct.IsCancellationRequested)
                    await RenameFilesAsync(ct);

                progressTracker.CompleteRun(jobId);
                var wasCancelled = ct.IsCancellationRequested && !stoppingToken.IsCancellationRequested;
                stopped = wasCancelled && !jobManager.IsStepPaused(JobType.Build);
                jobManager.SignalComplete(JobType.Build, jobId, wasCancelled);

                if (wasCancelled)
                    logger.LogInformation("Library build run {RunId} cancelled via cancel endpoint", jobId);
                else
                    logger.LogInformation("Library build run {RunId} complete", jobId);
            }
            // ct links the job's token to app shutdown: a cancel or pause landing mid-batch throws from
            // whatever the batch was awaiting, and that is the user's cancel, not a failed run.
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                progressTracker.CompleteRun(jobId);
                stopped = !jobManager.IsStepPaused(JobType.Build);
                jobManager.SignalComplete(JobType.Build, jobId, cancelled: true);
                if (stoppingToken.IsCancellationRequested)
                    logger.LogInformation("Library build run {RunId} stopped with application", jobId);
                else
                    logger.LogInformation("Library build run {RunId} cancelled mid-batch", jobId);
            }
            catch (Exception ex)
            {
                progressTracker.CompleteRun(jobId);
                jobManager.SignalFailed(JobType.Build, jobId);
                logger.LogError(ex, "Library builder run {RunId} failed", jobId);
                await Task.Delay(TimeSpan.FromSeconds(opts.LibraryBuilderIdleDelaySeconds), stoppingToken);
            }
        }
    }

    private const int SharedPathReportLimit = 50;

    // Surfaces library files two live rows claim (see SharedDestinationPathReport). The build guards
    // keep either row from overwriting the other, so without this log those rows only show up as a
    // collision failure if one of them happens to be rebuilt. Reporting must never stop the builder.
    private async Task ReportSharedDestinationPathsAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var shared = await SharedDestinationPathReport.FindAsync(db, SharedPathReportLimit, ct);
            if (shared.Count == 0)
                return;

            logger.LogWarning(
                "Library has {Count}{More} destination paths held by more than one live song; a rebuild of any of these rows fails with a path collision until one row is retired",
                shared.Count, shared.Count >= SharedPathReportLimit ? " or more" : "");
            foreach (var entry in shared)
            {
                logger.LogWarning(
                    "Shared destination path {DestinationPath} is held by songs {SongIds}",
                    entry.DestinationPath, string.Join(",", entry.SongIds));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Shared destination path report failed; continuing without it");
        }
    }

    // Idle-time sweep wrapper: rate-limited by AlbumSplitHealIntervalMinutes. Returns true when it
    // re-queued rows, so the caller can re-poll for pending work immediately instead of idling.
    private async Task<bool> TryIdleHealAsync(MusicEnricherOptions opts, CancellationToken ct)
    {
        var splitHealEnabled = opts.EnableAlbumIdentityReconciliation && opts.EnableAlbumSplitSelfHeal;
        if (!splitHealEnabled && !opts.EnableArtistCreditSelfHeal && !opts.EnableArtistCreditRepairSelfHeal)
            return false;
        if (DateTime.UtcNow - _lastHealUtc < TimeSpan.FromMinutes(opts.AlbumSplitHealIntervalMinutes))
            return false;

        // Same order as a run start: the repair can move rows between logical albums.
        var repairResult = await RepairArtistCreditsAsync(opts, ct);
        var result = await HealSplitAlbumsAsync(opts, ct);
        var creditResult = await HealArtistCreditsAsync(opts, ct);
        return result is { SongsRequeued: > 0 }
            || creditResult is { SongsRequeued: > 0 }
            || repairResult is { SongsRequeued: > 0 };
    }

    // A heal failure must never take down a build run (or the idle loop) — the per-folder
    // reconciliation still tags whatever does build consistently; log and move on.
    private async Task<AlbumSplitHealResult?> HealSplitAlbumsAsync(MusicEnricherOptions opts, CancellationToken ct)
    {
        if (!opts.EnableAlbumIdentityReconciliation || !opts.EnableAlbumSplitSelfHeal)
            return null;

        _lastHealUtc = DateTime.UtcNow;
        try
        {
            using var scope = scopeFactory.CreateScope();
            var healer = scope.ServiceProvider.GetRequiredService<IAlbumSplitHealer>();
            var result = await healer.HealAsync(ct);
            if (result.GroupsHealed > 0)
            {
                logger.LogInformation(
                    "Split-album self-heal: {Groups} albums converged, {Corrected} songs corrected, {Requeued} re-queued for re-tag",
                    result.GroupsHealed, result.SongsCorrected, result.SongsRequeued);
            }

            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Split-album self-heal failed; continuing without it");
            return null;
        }
    }

    private async Task RecoverRenamesAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        await scope.ServiceProvider.GetRequiredService<TrackFileRenamer>().RecoverAsync(ct);
    }

    // Whether the settings changed since the last renames and some file still has the other format's name.
    // The save time counts too: a format changed and changed back during a batch left files behind.
    private async Task<bool> RenamesDueAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var settings = await scope.ServiceProvider.GetRequiredService<IRuntimeSettingsService>().GetAsync(ct);
            var wanted = (settings.TrackFileNameFormat, settings.UpdatedAtUtc);
            if (_renamedFor == wanted)
                return false;
            if (await scope.ServiceProvider.GetRequiredService<TrackFileRenamer>().HasWorkAsync(settings.TrackFileNameFormat, ct))
                return true;

            _renamedFor = wanted;
            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not check library files for the configured file name format");
            return false;
        }
    }

    // A failure never stops the build: the old names still work, and the next run tries again.
    private async Task RenameFilesAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var settings = await scope.ServiceProvider.GetRequiredService<IRuntimeSettingsService>().GetAsync(ct);
            _renamedFor = (settings.TrackFileNameFormat, settings.UpdatedAtUtc);
            var renamed = await scope.ServiceProvider.GetRequiredService<TrackFileRenamer>()
                .RenameAsync(settings.TrackFileNameFormat, ct);
            if (renamed > 0)
            {
                logger.LogInformation(
                    "Renamed {Count} library files to the {Format} file name format", renamed, settings.TrackFileNameFormat);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _renamedFor = null;
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not rename library files to the configured file name format");
        }
    }

    // Same failure isolation as the split-album heal: a missing discrete credit only costs the
    // per-artist ARTISTS frames on that file — never block the build over it.
    private async Task<ArtistCreditHealResult?> HealArtistCreditsAsync(MusicEnricherOptions opts, CancellationToken ct)
    {
        if (!opts.EnableArtistCreditSelfHeal)
            return null;

        _lastHealUtc = DateTime.UtcNow;
        try
        {
            using var scope = scopeFactory.CreateScope();
            var healer = scope.ServiceProvider.GetRequiredService<IArtistCreditHealer>();
            return await healer.HealAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Artist-credit self-heal failed; continuing without it");
            return null;
        }
    }

    // Same failure isolation again: an unrepaired credit is the state the library is already in —
    // never block the build over it.
    private async Task<ArtistCreditRepairResult?> RepairArtistCreditsAsync(MusicEnricherOptions opts, CancellationToken ct)
    {
        if (!opts.EnableArtistCreditRepairSelfHeal)
            return null;

        _lastHealUtc = DateTime.UtcNow;
        try
        {
            using var scope = scopeFactory.CreateScope();
            var healer = scope.ServiceProvider.GetRequiredService<IArtistCreditRepairHealer>();
            return await healer.HealAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Artist-credit repair failed; continuing without it");
            return null;
        }
    }

    private async Task<int> CountPendingAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        // Same candidate set the batch query uses — including the lyrics-wait gate — so the poll never
        // reports work the builder would skip (which would busy-loop the idle waiter).
        return await LibraryBuildQuery.BuildCandidates(
                db.Songs.IgnoreQueryFilters().AsNoTracking(),
                LibraryBuildQuery.LyricsWaitCutoff(options.Value),
                options.Value.MaxLibraryBuildAttempts,
                options.Value.EnableBuildNeedsReview,
                db.UpgradeRequests.IgnoreQueryFilters(),
                options.Value.StorageMode == StorageMode.Hosted)
            .CountAsync(ct);
    }
}
