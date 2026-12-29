using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Download;

/// <summary>
/// Pipeline stage that fetches Pending <see cref="WishlistItem"/>s via the configured
/// <see cref="IDownloadProvider"/> into the writable <see cref="MusicEnricherOptions.DownloadDirectory"/>
/// staging dir, then auto-triggers a scan so the existing scan→fingerprint→enrich→build pipeline ingests
/// the files. Items already in the local library (an exact <c>InLibrary</c> match in the Spotify match
/// cache) are skipped, not downloaded. Runs trigger-first then auto-sweeps, mirroring
/// <see cref="Scanner.FingerprintBackgroundService"/>. The batch logic lives in
/// <see cref="WishlistDownloadProcessor"/> (testable in isolation).
/// <para>
/// Every pass runs for each account whose requests may be fetched (<see cref="DownloadOwners"/>), read
/// again each time, and a batch is shared between them (<see cref="DownloadRotation"/>). With hosted
/// storage off that is the library owner alone.
/// </para>
/// </summary>
public class DownloadBackgroundService(
    IServiceScopeFactory scopeFactory,
    JobManager jobManager,
    DownloadProgressTracker progressTracker,
    IOwnerLookupService ownerLookup,
    IOptionsMonitor<MusicEnricherOptions> options,
    Settings.IRuntimeSettingsService runtimeSettings,
    ILogger<DownloadBackgroundService> logger,
    IProviderRegistry? providerRegistry = null) : BackgroundService
{
    private static readonly TimeSpan RecoverySweepInterval = TimeSpan.FromHours(1);

    private long _round;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opts = options.CurrentValue;
        logger.LogInformation(
            "Download background service started. Enabled={Enabled}, Providers={Providers}, Concurrency={Concurrency}",
            opts.EnableWishlistDownloads, string.Join(", ", DownloadProviderChain.Names(opts)), opts.DownloadConcurrency);

        var recoveryNeeded = true;
        var lastRecoveryUtc = DateTime.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            var observedChange = providerRegistry?.ObserveChanges(ProviderCategory.Download);
            // This pass answers every wake raised so far; one raised from here on ends the idle wait.
            while (jobManager.DownloadWakes.TryRead(out _)) { }

            // Finish publishing downloads a crash left parked, link any already-downloaded items the
            // scanner has since ingested, and reclaim any items left Downloading by a crash/restart
            // mid-fetch (we're between runs here, so a Downloading item can only be stale).
            // Recovery walks DownloadDirectory recursively, so run it at startup, after any download
            // run completes or fails, and at most hourly while idle.
            try
            {
                if (recoveryNeeded || DateTime.UtcNow - lastRecoveryUtc >= RecoverySweepInterval)
                {
                    var recoveredMemberRows = await RunInScopeAsync((db, processor) =>
                        processor.RecoverParkedDownloadsAsync(db, stoppingToken));
                    if (recoveredMemberRows > 0
                        && jobManager.TryStartJobUnlessPaused(JobType.Fingerprint, out var fpJobId))
                        logger.LogInformation("Auto-triggered fingerprint {FpJobId} after recovering {Count} downloaded song(s)", fpJobId, recoveredMemberRows);
                    recoveryNeeded = false;
                    lastRecoveryUtc = DateTime.UtcNow;
                }
                // Reclaim stale Downloading rows and heal dangling/unlinked Downloaded rows for every
                // non-demo account, including accounts that were revoked, disabled, or parked by a switch
                // to Folders mode while a download was in flight. Resetting to Pending cannot claim work
                // for ineligible accounts because CountPendingAsync and ProcessRoundAsync remain gated.
                await RunInScopeAsync(async (db, processor) =>
                {
                    var linkOwners = await db.WishlistItems
                        .IgnoreQueryFilters()
                        .ExcludingDemoTenant()
                        .Where(w => w.Status == WishlistItemStatus.Downloaded
                            && w.DownloadedFilePath != null
                            && (w.DownloadedSongId == null
                                || (w.DownloadedSong != null && w.DownloadedSong.DeletedAtUtc != null)))
                        .Select(w => w.OwnerUserId)
                        .Distinct()
                        .ToListAsync(stoppingToken);
                    foreach (var ownerId in linkOwners)
                        await processor.LinkDownloadedItemsAsync(db, ownerId, stoppingToken);

                    var staleOwners = await db.WishlistItems
                        .IgnoreQueryFilters()
                        .ExcludingDemoTenant()
                        .Where(w => w.Status == WishlistItemStatus.Downloading)
                        .Select(w => w.OwnerUserId)
                        .Distinct()
                        .ToListAsync(stoppingToken);
                    foreach (var ownerId in staleOwners)
                        await processor.ResetStaleDownloadingAsync(db, ownerId, stoppingToken);

                    return 0;
                });
                await SettleArrivalsAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Wishlist download linker/recovery pass failed");
            }

            opts = options.CurrentValue;
            Guid jobId;
            CancellationToken jobToken;
            int pendingCount;

            Guid? claimedJobId = null;
            try
            {
                // Downloads land in the dedicated writable staging dir (not the read-only source mount).
                // Ready = feature on + a directory configured that we can create + at least one enabled download provider.
                var hasProvider = providerRegistry is null
                    || await providerRegistry.HasAnyEnabledAsync(ProviderCategory.Download, stoppingToken);
                var ready = opts.EnableWishlistDownloads && hasProvider && EnsureDownloadDirectory(opts.DownloadDirectory);

                if (jobManager.DownloadTriggers.TryRead(out var manualJobId))
                {
                    claimedJobId = manualJobId;
                    jobId = manualJobId;
                    jobToken = jobManager.GetCancellationToken(JobType.Download);
                    if (!ready)
                    {
                        logger.LogInformation(
                            "Download {JobId} skipped — {Reason}", jobId,
                            !opts.EnableWishlistDownloads
                                ? "wishlist downloads are disabled"
                                : !hasProvider
                                    ? "all download providers are disabled in Settings"
                                    : "no writable download directory is configured");
                        jobManager.SignalComplete(JobType.Download, jobId, cancelled: true);
                        continue;
                    }
                    pendingCount = await CountPendingAsync(stoppingToken);
                }
                else
                {
                    // No explicit trigger queued. Only auto-sweep Pending items in the background when the
                    // feature is ready AND auto-download is enabled; otherwise wait for an explicit trigger
                    // so the instance never fetches on its own (e.g. PR previews stay manual/opt-in, while
                    // production auto-downloads for the owner). The auto-download flag is a runtime setting
                    // (overlays MusicEnricher:AutoDownloadWishlist) so the owner can flip it from the UI.
                    var autoDownload = (await runtimeSettings.GetAsync(stoppingToken)).AutoDownloadWishlist;
                    var autoSweep = ready && autoDownload;
                    pendingCount = autoSweep ? await CountPendingAsync(stoppingToken) : 0;

                    if (!autoSweep || pendingCount == 0)
                    {
                        await WaitForWorkAsync(
                            jobManager, TimeSpan.FromSeconds(opts.DownloadIdleDelaySeconds), stoppingToken,
                            providerRegistry, observedChange);
                        continue;
                    }

                    jobId = Guid.NewGuid();
                    if (!jobManager.TryRegisterAutoJob(JobType.Download, jobId, out jobToken))
                    {
                        await Task.Delay(TimeSpan.FromSeconds(opts.DownloadIdleDelaySeconds), stoppingToken);
                        continue;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                // The database can be away here as well; the next pass asks again.
                logger.LogError(ex, "Looking for wishlist downloads failed");
                if (claimedJobId is { } claimed)
                    jobManager.SignalFailed(JobType.Download, claimed);
                await Task.Delay(TimeSpan.FromSeconds(opts.DownloadIdleDelaySeconds), stoppingToken);
                continue;
            }

            var producedForLibraryOwner = false;
            var producedForOthers = false;
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, jobToken);
            var ct = linkedCts.Token;

            try
            {
                progressTracker.StartRun(jobId, pendingCount);
                recoveryNeeded = true;
                logger.LogInformation("Starting download run {RunId} with {PendingCount} pending items", jobId, pendingCount);

                while (!ct.IsCancellationRequested)
                {
                    var round = await RunInScopeAsync(async (db, processor) =>
                        await processor.ProcessRoundAsync(db, await EligibleOwnersAsync(db, ct), _round++, ct,
                            published => ShowPublishedAsync(published, jobId, stoppingToken)));
                    if (round.DownloadedForLibraryOwner > 0) producedForLibraryOwner = true;
                    if (round.DownloadedForOthers > 0) producedForOthers = true;
                    await SettleArrivalsAsync(ct);
                    if (round.Processed == 0) break;
                }

                progressTracker.CompleteRun(jobId);
                var wasCancelled = ct.IsCancellationRequested && !stoppingToken.IsCancellationRequested;
                jobManager.SignalComplete(JobType.Download, jobId, wasCancelled);

                // ShowPublishedAsync made songs of most files as they arrived. This pass over the whole folder
                // picks up what it could not, and starts fingerprinting in manual mode.
                //
                // New files landed in the staging dir — ingest them NOW instead of queueing a full
                // scan job. A full scan sweeps the entire (possibly huge, network-mounted) source
                // library before it reaches the downloads root, and can't even start while another
                // scan is running — either way a just-imported track would sit "Downloaded" for
                // minutes. The downloads root is tiny, so a direct, progress-silent index takes
                // seconds, may safely run alongside an in-flight scan (per-root reconciliation),
                // and hands the rows straight to fingerprinting, which cascades per-row into
                // enrichment. This is an explicit acquisition, so it must not stall in manual
                // (AutoStartPipeline off) mode — the fingerprint trigger below is an explicit job.
                //
                // Anyone else's files already have their rows (the processor wrote them), so they only
                // need fingerprinting, and only when that step is not paused: another account's
                // download must never resume the library owner's step.
                if (!wasCancelled && producedForLibraryOwner)
                    await FastIngestDownloadsAsync(opts.DownloadDirectory, jobId, stoppingToken);
                else if (!wasCancelled && producedForOthers
                    && jobManager.TryStartJobUnlessPaused(JobType.Fingerprint, out var fpJobId))
                    logger.LogInformation("Auto-triggered fingerprint {FpJobId} after download run {RunId}", fpJobId, jobId);

                logger.LogInformation("Download run {RunId} {Outcome}", jobId, wasCancelled ? "cancelled" : "complete");
            }
            // ct links the job's token to app shutdown: a cancel or pause landing mid-batch throws from
            // whatever the batch was awaiting, and that is the user's cancel, not a failed run.
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                progressTracker.CompleteRun(jobId);
                jobManager.SignalComplete(JobType.Download, jobId, cancelled: true);
                if (stoppingToken.IsCancellationRequested)
                    logger.LogInformation("Download run {RunId} stopped with application", jobId);
                else
                    logger.LogInformation("Download run {RunId} cancelled mid-batch", jobId);
            }
            catch (Exception ex)
            {
                progressTracker.CompleteRun(jobId);
                jobManager.SignalFailed(JobType.Download, jobId);
                logger.LogError(ex, "Download run {RunId} failed", jobId);
                await Task.Delay(TimeSpan.FromSeconds(opts.DownloadIdleDelaySeconds), stoppingToken);
            }
        }
    }

    /// <summary>
    /// The idle wait: returns once a download is triggered, the worker is woken, a download provider is
    /// switched on or off (<paramref name="observedChange"/>, when there is a registry), or
    /// <paramref name="idle"/> passes. It reads neither channel, so whatever arrived is still there for
    /// the next pass. A shared work signal avoids registering idle waiters on the channels.
    /// </summary>
    internal static async Task WaitForWorkAsync(
        JobManager jobs, TimeSpan idle, CancellationToken ct,
        IProviderRegistry? providers = null, Task? observedChange = null)
    {
        using var waits = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await Task.WhenAny(
            jobs.WaitForDownloadWorkAsync(waits.Token),
            providers is not null
                ? providers.WaitForChangeOrDelayAsync(ProviderCategory.Download, idle, waits.Token, observedChange)
                : Task.Delay(idle, waits.Token));
        await waits.CancelAsync();
    }

    /// <summary>
    /// Fast post-download ingest: index only the downloads root (seconds), link the fresh rows to
    /// their wishlist items right away (so the UI shows the track the moment it exists), then kick
    /// fingerprinting. Falls back to the old full-scan trigger if the direct index fails.
    /// </summary>
    private async Task FastIngestDownloadsAsync(string downloadDirectory, Guid downloadRunId, CancellationToken ct)
    {
        try
        {
            using (var scope = scopeFactory.CreateScope())
            {
                var indexService = scope.ServiceProvider.GetRequiredService<Scanner.IIndexService>();
                var result = await indexService.IndexAsync(Guid.NewGuid(), downloadDirectory, reportProgress: false, ct);
                logger.LogInformation(
                    "Fast-ingested downloads after run {RunId}: {New} new, {Changed} changed in {Duration:F1}s",
                    downloadRunId, result.NewFiles, result.ChangedFiles, result.Duration.TotalSeconds);
            }

            await RunInScopeAsync((db, processor) =>
                processor.LinkDownloadedItemsAsync(db, ownerLookup.OwnerUserId, ct));

            if (jobManager.TryStartJobUnlessPaused(JobType.Fingerprint, out var fpJobId))
                logger.LogInformation("Auto-triggered fingerprint {FpJobId} after download run {RunId}", fpJobId, downloadRunId);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Fast ingest after download run {RunId} failed — falling back to a scan job", downloadRunId);
            if (jobManager.TryStartJobUnlessPaused(JobType.Scan, out var scanJobId))
            {
                jobManager.MarkForcePipelineCascade(scanJobId);
                logger.LogInformation("Auto-triggered scan {ScanJobId} after download run {RunId}", scanJobId, downloadRunId);
            }
        }
    }

    /// <summary>
    /// Makes songs of the library owner's files that arrived while the run goes on; anyone else's have
    /// their rows already. Starts no fingerprinting: the automatic pipeline finds the songs itself, and in
    /// manual mode a run still busy here would swallow the start at the end of the download run.
    /// Never fails the run: <see cref="FastIngestDownloadsAsync"/> or the next scan picks up what is missed.
    /// </summary>
    private async Task ShowPublishedAsync(PublishedDownloads published, Guid downloadRunId, CancellationToken ct)
    {
        if (!published.ForLibraryOwner)
            return;
        try
        {
            using (var scope = scopeFactory.CreateScope())
                await scope.ServiceProvider.GetRequiredService<Scanner.IIndexService>()
                    .IndexNewFilesAsync(published.Paths, ct);

            // The index links only songs it makes; this links a second request for a file that was one already.
            await RunInScopeAsync((db, processor) =>
                processor.LinkDownloadedItemsAsync(db, ownerLookup.OwnerUserId, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Showing finished downloads during run {RunId} failed; the end of the run tries again", downloadRunId);
        }
    }

    private async Task<T> RunInScopeAsync<T>(Func<MusicHoarderDbContext, WishlistDownloadProcessor, Task<T>> work)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var processor = scope.ServiceProvider.GetRequiredService<WishlistDownloadProcessor>();
        return await work(db, processor);
    }

    /// <summary>
    /// Gives songs that arrived what was waiting for them. Once a pass and after every round, which reaches a
    /// song however its request was linked: the passes above and an import link requests too.
    /// </summary>
    private async Task SettleArrivalsAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<Library.ReplacedSongState>().MoveArrivedAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Moving the state of replaced songs failed; the next pass tries again");
        }

        try
        {
            using var scope = scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<Library.ArrivalWishes>().GrantArrivedAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Liking and filing arrived songs failed; the next pass tries again");
        }
    }

    private Task<IReadOnlyList<Guid>> EligibleOwnersAsync(MusicHoarderDbContext db, CancellationToken ct) =>
        DownloadOwners.EligibleAsync(db, options.CurrentValue.StorageMode, ct);

    /// <summary>
    /// What a run would claim: the same accounts and the same rows as the batch, so the idle loop
    /// neither spins on work no batch takes nor sleeps through work one would.
    /// </summary>
    private Task<int> CountPendingAsync(CancellationToken ct) =>
        RunInScopeAsync(async (db, processor) =>
        {
            var total = 0;
            foreach (var ownerId in await EligibleOwnersAsync(db, ct))
                total += await processor.ClaimableCountAsync(db, ownerId, ct);
            return total;
        });

    /// <summary>Returns true if a download directory is configured and exists (creating it if needed).</summary>
    private bool EnsureDownloadDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        try
        {
            Directory.CreateDirectory(directory);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Wishlist download directory {Directory} is not writable", directory);
            return false;
        }
    }
}
