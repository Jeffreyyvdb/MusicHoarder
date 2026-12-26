using Microsoft.AspNetCore.Mvc;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Auth.Middleware;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Metadata;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Pipeline;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Endpoints;

public static class EnrichmentEndpoints
{
    private static readonly TimeSpan ProgressSessionRecheckInterval = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions SseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static IEndpointRouteBuilder MapEnrichmentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/enrichment").WithTags("Enrichment");

        group.MapPost("/scan", (JobManager jobManager, IDirectoryAvailability availability) =>
            {
                if (!availability.Current.SourceAvailable)
                    return Results.Conflict(new { message = "Source directory is offline. Reconnect to your music library before scanning." });

                if (!jobManager.TryStartJob(JobType.Scan, out var jobId, out _))
                    return Results.Conflict(new { message = "A job is already running. Use POST /api/enrichment/cancel to stop it first." });

                return Results.Accepted("/api/enrichment/status", new { jobId });
            })
            .WithName("TriggerEnrichmentScan")
            .WithSummary("Trigger the ScannerService to index the source library.")
            .RequireAdmin();

        group.MapPost("/enrich", async (
                EnrichmentPipelineChannel channel,
                MusicHoarderDbContext db,
                IEnrichmentOrchestrator orchestrator,
                CancellationToken ct) =>
            {
                // Enrichment is channel-fed by always-running workers (no discrete "enrich job"), so
                // this trigger enqueues every song that's ready for enrichment plus any whose
                // provider-attempt cooldown has elapsed. Works whether or not AutoStartPipeline is on.
                var enqueued = await EnqueueReadyAndRetryableAsync(db, orchestrator, channel, "Manual enrich — all tracks", ct);
                return Results.Accepted("/api/enrichment/status", new { enqueued });
            })
            .WithName("TriggerEnrich")
            .WithSummary("Enqueue all pending/retryable tracks for enrichment via the always-running enrichment workers.")
            .RequireAdmin();

        group.MapGet("/stuck", async (
                MusicHoarderDbContext db,
                IOptions<MusicEnricherOptions> options,
                CancellationToken ct) =>
            {
                // Matched tracks that stall before they reach the destination library, and never recover on
                // their own — visible nowhere else in the UI. "Quarantined" = failed the build too many
                // times (needs a manual re-build); "lyricsHeld" = build-ready but waiting on the
                // lyrics-before-build gate (clears itself once lyrics resolve or the wait times out).
                var opts = options.Value;
                var max = opts.MaxLibraryBuildAttempts;

                var quarantined = await db.Songs
                    .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsDuplicate)
                    .ExcludingDemoTenant()
                    .Where(s => s.EnrichmentStatus == EnrichmentStatus.Matched)
                    .Where(s => s.LibraryBuildStatus == LibraryBuildStatus.Failed && s.LibraryBuildAttempts >= max)
                    .CountAsync(ct);

                // Held only by the lyrics gate = (build-ready ignoring the gate) − (build-ready with the gate).
                var hosted = opts.StorageMode == StorageMode.Hosted;
                var cutoff = LibraryBuildQuery.LyricsWaitCutoff(opts);
                var lyricsHeld = cutoff is null
                    ? 0
                    : await LibraryBuildQuery.BuildCandidates(db.Songs, lyricsWaitCutoff: null, max, upgradeRequests: db.UpgradeRequests, hostedStorage: hosted).CountAsync(ct)
                      - await LibraryBuildQuery.BuildCandidates(db.Songs, cutoff, max, upgradeRequests: db.UpgradeRequests, hostedStorage: hosted).CountAsync(ct);

                var failedEnrichment = await db.Songs
                    .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsDuplicate)
                    .ExcludingDemoTenant()
                    .CountAsync(s => s.EnrichmentStatus == EnrichmentStatus.Failed, ct);

                return Results.Ok(new { quarantined, lyricsHeld, failedEnrichment });
            })
            .WithName("GetStuckCounts")
            .WithSummary("Counts of Matched tracks stuck before the destination library: build-quarantined and lyrics-held.")
            .RequireAdmin();

        group.MapGet("/stuck/items", GetStuckItems)
            .WithName("GetStuckItems")
            .WithSummary("Lists failed enrichment tracks (with EnrichmentError) and build-quarantined tracks (with LibraryBuildError and LibraryBuildAttempts).")
            .RequireAdmin();

        group.MapPost("/rebuild/quarantined", RebuildQuarantinedEndpoint)
            .WithName("RebuildQuarantined")
            .WithSummary("Calls ResetLibraryBuild() on selected or all build-quarantined tracks and starts a library build job.")
            .RequireAdmin();

        group.MapPost("/enrich/song/{id:int}", async (
                int id,
                bool? reset,
                MusicHoarderDbContext db,
                IEnrichmentOrchestrator orchestrator,
                JobManager jobManager,
                CancellationToken ct) =>
            {
                var song = await db.Songs
                    .Include(s => s.ProviderAttempts)
                    .FirstOrDefaultAsync(s => s.Id == id, ct);
                if (song is null || song.IsDeleted)
                    return Results.NotFound(new { message = $"Song with id {id} not found." });

                var doReset = reset == true;
                // The enrichment would skip an approved song, after its library build was already reset.
                if (doReset && song.IsManuallyApproved)
                    return Results.UnprocessableEntity(new { message = "This song was approved by hand. Reset its metadata first." });
                if (doReset)
                {
                    song.ResetEnrichment(restoreOriginal: true);
                    song.ResetLibraryBuild();
                    await db.SaveChangesAsync(ct);
                }

                // Run synchronously so the caller gets the exact outcome for this one song —
                // ideal for targeted testing.
                var outcome = await orchestrator.ProcessSongAsync(id, ct);

                // Chain a build so a manual single-song enrich lands in the library even when
                // AutoStartPipeline is off (mirrors the cycle-completion trigger of the channel-fed
                // /enrich and /enrich/folder paths). No-op if a build is already running.
                if (outcome == EnrichmentOutcome.Matched)
                    jobManager.TryStartJob(JobType.Build, out _, out _);

                return Results.Ok(new { songId = id, reset = doReset, outcome = outcome.ToString() });
            })
            .WithName("EnrichSong")
            .WithSummary("Enrich a single song by id and return the outcome. Pass reset=true to clear prior attempts first.")
            .RequireAdmin();

        group.MapPost("/enrich/folder", async (
                string path,
                bool? reset,
                EnrichmentPipelineChannel channel,
                MusicHoarderDbContext db,
                IOptions<MusicEnricherOptions> options,
                CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(path))
                    return Results.BadRequest(new { message = "A folder path is required." });

                var doReset = reset == true;
                var prefix = ResolveFolderPrefix(options.Value.SourceDirectory, path);
                var query = FolderEnrichmentCandidates(db, prefix);

                List<int> ids;
                if (doReset)
                {
                    var songs = await query.Include(s => s.ProviderAttempts).ToListAsync(ct);
                    foreach (var song in songs)
                    {
                        song.ResetEnrichment(restoreOriginal: true);
                        song.ResetLibraryBuild();
                    }
                    await db.SaveChangesAsync(ct);
                    ids = songs.Select(s => s.Id).ToList();
                }
                else
                {
                    ids = await query.Select(s => s.Id).ToListAsync(ct);
                }

                channel.EnqueueRange(ids, label: $"Manual enrich — {FolderDisplayName(path)}");
                return Results.Accepted("/api/enrichment/status", new { folder = path, enqueued = ids.Count, reset = doReset });
            })
            .WithName("EnrichFolder")
            .WithSummary("Enqueue every song under a source folder (recursively) for enrichment. Pass reset=true to clear prior attempts first.")
            .RequireAdmin();

        // One-time heal for wishlist downloads whose files carry the downloader's native tags (yt-dlp
        // wrote the YouTube channel into ARTIST and the video title into TITLE), which blocked enrichment
        // with artist/title-mismatch warnings. Re-stamps every linked download from its authoritative
        // WishlistItem identity — both the file (durable against re-scans) and the row — then resets and
        // re-enqueues it. Idempotent: re-running re-stamps from the same source and re-enrich.
        //
        // Runs detached (returns 202 immediately): re-stamping thousands of files is far longer than a
        // reverse-proxy request timeout, so the work runs on a background task with its own DI scope and
        // the app-stopping token (not the request's, which is cancelled the moment the client/proxy
        // disconnects). Progress shows on /api/enrichment/status as each batch is enqueued.
        group.MapPost("/restamp-wishlist-downloads", (
                EnrichmentPipelineChannel channel,
                IServiceScopeFactory scopeFactory,
                IOwnerLookupService ownerLookup,
                IHostApplicationLifetime lifetime,
                ILoggerFactory loggerFactory) =>
            {
                var logger = loggerFactory.CreateLogger("RestampWishlistDownloads");
                var ownerId = ownerLookup.OwnerUserId;

                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var scope = scopeFactory.CreateScope();
                        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
                        await RestampWishlistDownloadsAsync(
                            db,
                            ownerId,
                            scope.ServiceProvider.GetRequiredService<IDownloadArtworkEmbedder>(),
                            ids => channel.EnqueueRange(ids, label: "Re-stamp wishlist downloads"),
                            logger,
                            lifetime.ApplicationStopping,
                            scope.ServiceProvider.GetRequiredService<Assets.AudioAssetRegistry>());
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Re-stamp wishlist downloads run failed");
                    }
                });

                return Results.Accepted("/api/enrichment/status", new { started = true });
            })
            .WithName("RestampWishlistDownloads")
            .WithSummary("Re-stamp every linked wishlist download from its known Spotify identity (file + DB) and re-enqueue for enrichment (runs in the background). Heals downloads poisoned by the downloader's native YouTube tags.")
            .RequireAdmin();

        group.MapPost("/fingerprint", (JobManager jobManager, IDirectoryAvailability availability) =>
            {
                if (!availability.Current.SourceAvailable)
                    return Results.Conflict(new { message = "Source directory is offline. Reconnect to your music library before fingerprinting." });

                if (!jobManager.TryStartJob(JobType.Fingerprint, out var jobId, out _))
                    return Results.Conflict(new { message = "Fingerprint step is already running." });

                return Results.Accepted("/api/enrichment/status", new { jobId });
            })
            .WithName("TriggerFingerprint")
            .WithSummary("Trigger the FingerprintService to fingerprint tracks with missing fingerprints.")
            .RequireAdmin();

        group.MapPost("/build", (JobManager jobManager, IDirectoryAvailability availability, IOptions<MusicEnricherOptions> options) =>
            {
                if (!availability.Current.CanBuild(options.Value.StorageMode))
                    return Results.Conflict(new { message = "Source/destination directory is offline. Reconnect to your music library before building." });

                if (!jobManager.TryStartJob(JobType.Build, out var jobId, out _))
                    return Results.Conflict(new { message = "Build step is already running." });

                return Results.Accepted("/api/enrichment/status", new { jobId });
            })
            .WithName("TriggerBuild")
            .WithSummary("Trigger the LibraryBuilderService to copy and tag matched tracks to the destination.")
            .RequireAdmin();

        group.MapPost("/rebuild/album", RebuildAlbum)
            .WithName("RebuildAlbum")
            .WithSummary("Consolidate an album against its canonical tracklist (fix split year-folders / duplicate track numbers) and re-queue it for re-tag; falls back to a plain in-place re-tag when no canonical album exists.")
            .RequireAdmin();

        group.MapGet("/split-albums", async (
                [FromServices] InboxNameSuggestionRefresher suggestions, ICurrentUserAccessor currentUser, CancellationToken ct) =>
            {
                var splitGroups = await suggestions.ReadSplitAlbumsAsync(currentUser.UserId, ct);
                return Results.Ok(new { count = splitGroups.Count, groups = splitGroups });
            })
            .WithName("ListSplitAlbums")
            .WithSummary("Dry-run report of split albums: logical albums whose tracks disagree on identity (release id / album / year / album artist), with the identity a self-heal pass would elect. Empty when the self-heal safeguard has converged everything.")
            .RequireAdmin();

        group.MapPost("/split-albums/heal", async (
                IAlbumSplitHealer healer,
                IDirectoryAvailability availability,
                JobManager jobManager,
                IOptions<MusicEnricherOptions> options,
                CancellationToken ct) =>
            {
                if (!availability.Current.CanBuild(options.Value.StorageMode))
                    return Results.Conflict(new { message = "Source/destination directory is offline. Reconnect to your music library before healing." });

                var result = await healer.HealAsync(ct);

                // Wake the builder so re-queued rows re-tag now instead of on the next idle sweep.
                // A 409 from an already-running build isn't an error — the re-queue still stands.
                jobManager.TryStartJob(JobType.Build, out var jobId, out _);

                return Results.Ok(new
                {
                    result.GroupsHealed,
                    result.SongsCorrected,
                    result.SongsRequeued,
                    jobId,
                });
            })
            .WithName("HealSplitAlbums")
            .WithSummary("Run the split-album self-heal now: elect one identity per logical album, correct disagreeing tracks and re-queue built ones for re-tag. Same pass the builder runs when idle.")
            .RequireAdmin()
            .SettlesInboxNameSuggestions(_ => new InboxNameDecision.SplitAlbumsHealed());

        group.MapGet("/missing-artist-credits", async (IArtistCreditHealer healer, CancellationToken ct) =>
            {
                var gaps = await healer.DetectAsync(ct);
                return Results.Ok(new { count = gaps.Count, songs = gaps });
            })
            .WithName("ListMissingArtistCredits")
            .WithSummary("Dry-run report of matched songs missing their discrete artist credit (Artists), with the credit the artist-credit self-heal would backfill from the stored MusicBrainz/Spotify attempt. Empty when the self-heal has converged everything.")
            .RequireAdmin();

        group.MapGet("/artist-credit-repairs", async (IArtistCreditRepairHealer healer, CancellationToken ct) =>
            {
                var repairs = await healer.DetectAsync(ct);
                return Results.Ok(new
                {
                    count = repairs.Count,
                    songCount = repairs.Select(r => r.SongId).Distinct().Count(),
                    repairs,
                });
            })
            .WithName("ListArtistCreditRepairs")
            .WithSummary("Dry-run report of the artist-credit repair: every field it would write — collab/featuring album artists back to the lead, display credits an artist merge or merge alias cut to the lead, phantom \"feat.\" artists and misplaced credit splits — with the current and repaired value and the repair (audit source) that writes it. Empty when the repair has converged everything.")
            .RequireAdmin();

        group.MapPost("/cancel", (JobManager jobManager, EnrichmentPipelineChannel channel) =>
            {
                var cancelled = jobManager.Cancel();
                // Enrichment workers aren't driven by the job CTS — drain the channel and end the
                // cycle explicitly so the Enrich step doesn't stay stuck Running.
                channel.ResetCycle(cancelled: true);

                if (!cancelled)
                    return Results.Ok(new { message = "No job is currently running." });

                return Results.Ok(new { message = "Cancellation requested for the running job." });
            })
            .WithName("CancelJob")
            .WithSummary("Cancel the currently running job.")
            .RequireAdmin();

        group.MapPost("/pause", (string step, JobManager jobManager) =>
            {
                if (!ProgressSnapshotFactory.TryParseJobType(step, out var jobType))
                    return Results.BadRequest(new { message = $"Invalid step '{step}'. Use scan, fingerprint, enrich, or build." });

                jobManager.PauseStep(jobType);
                return Results.Ok(new { message = $"{step} paused.", step, paused = true });
            })
            .WithName("PauseStep")
            .WithSummary("Pause a pipeline step. Cancels any in-flight job for that step and prevents auto-triggering.")
            .RequireAdmin();

        group.MapPost("/resume", (string step, JobManager jobManager) =>
            {
                if (!ProgressSnapshotFactory.TryParseJobType(step, out var jobType))
                    return Results.BadRequest(new { message = $"Invalid step '{step}'. Use scan, fingerprint, enrich, or build." });

                jobManager.ResumeStep(jobType);
                return Results.Ok(new { message = $"{step} resumed.", step, paused = false });
            })
            .WithName("ResumeStep")
            .WithSummary("Resume a paused pipeline step so it can auto-trigger again.")
            .RequireAdmin();

        group.MapGet("/status", (
                JobManager jobManager,
                ScanProgressTracker scanTracker,
                FingerprintProgressTracker fingerprintTracker,
                EnrichmentProgressTracker enrichmentTracker,
                LibraryBuilderProgressTracker buildTracker,
                DownloadProgressTracker downloadTracker,
                ICurrentUserAccessor currentUser) =>
            {
                var snapshot = currentUser.User?.IsAdmin == true
                    ? ProgressSnapshotFactory.Create(
                        jobManager, scanTracker, fingerprintTracker, enrichmentTracker, buildTracker, downloadTracker)
                    : ProgressSnapshotFactory.Idle;
                return Results.Ok(new { Progress = snapshot });
            })
            .WithName("GetEnrichmentStatus")
            .WithSummary("Get the current job status and a progress snapshot.");

        group.MapGet("/library-availability", (IDirectoryAvailability availability, ICurrentUserAccessor currentUser) =>
            {
                var current = availability.Current;
                return currentUser.User?.IsAdmin == true
                    ? Results.Ok(current)
                    : Results.Ok(current with { SourceDirectory = string.Empty, DestinationDirectory = string.Empty });
            })
            .WithName("GetLibraryAvailability")
            .WithSummary("Whether the configured source/destination directories are currently reachable.");

        group.MapGet("/progress", StreamProgress)
            .WithName("StreamEnrichmentProgress")
            .WithSummary("SSE stream that emits a ProgressSnapshot every second while a job is running.");

        group.MapPost("/purge-post-fingerprint", (
                JobManager jobManager,
                IServiceScopeFactory scopeFactory,
                PurgeStatusTracker tracker,
                ICurrentUserAccessor currentUser,
                ILoggerFactory loggerFactory) =>
                StartPurge(
                    mode: "post-fingerprint",
                    jobManager,
                    scopeFactory,
                    tracker,
                    currentUser.UserId,
                    loggerFactory,
                    (service, jobId, ownerUserId, ct) => service.ResetPostFingerprintAsync(jobId, ownerUserId, ct)))
            .WithName("PurgePostFingerprint")
            .WithSummary("Start a background reset of enrichment, lyrics, duplicate, and library-build state. Returns 202 Accepted with a jobId; poll /purge-status for progress.")
            .RequireAdmin();

        group.MapPost("/purge-all", (
                JobManager jobManager,
                IServiceScopeFactory scopeFactory,
                PurgeStatusTracker tracker,
                ICurrentUserAccessor currentUser,
                ILoggerFactory loggerFactory) =>
                StartPurge(
                    mode: "all",
                    jobManager,
                    scopeFactory,
                    tracker,
                    currentUser.UserId,
                    loggerFactory,
                    (service, jobId, ownerUserId, ct) => service.PurgeAllAsync(jobId, ownerUserId, ct)))
            .WithName("PurgeAll")
            .WithSummary("Start a background hard-delete of every song, provider attempt, cached Spotify match, and copied destination file. Returns 202 Accepted.")
            .RequireAdmin();

        group.MapGet("/purge-status", (PurgeStatusTracker tracker, ICurrentUserAccessor currentUser) =>
                Results.Ok(currentUser.User?.IsAdmin == true ? tracker.Get() : PurgeSnapshot.Idle))
            .WithName("GetPurgeStatus")
            .WithSummary("Get the current purge status snapshot. Includes the last completed result until a new purge starts.");

        group.MapGet("/staged-sources/preview", async (
                StagedSourceReleaseService service,
                ICurrentUserAccessor currentUser,
                CancellationToken ct) =>
                Results.Ok(await service.PreviewAsync(currentUser.UserId, ct)))
            .WithName("PreviewStagedSourceRelease")
            .WithSummary("Dry run of the staged-source release: how many built downloads still hold a staged copy, and how many bytes that is. Reads no files.")
            .RequireAdmin();

        group.MapPost("/staged-sources/release", (
                JobManager jobManager,
                IServiceScopeFactory scopeFactory,
                StagedSourceReleaseTracker tracker,
                ICurrentUserAccessor currentUser,
                ILoggerFactory loggerFactory) =>
                StartStagedSourceRelease(jobManager, scopeFactory, tracker, currentUser.UserId, loggerFactory))
            .WithName("ReleaseStagedSources")
            .WithSummary("Start a background release of every built download's staged copy (after verifying its library copy). Returns 202 Accepted with a jobId; poll /staged-sources/status for progress.")
            .RequireAdmin();

        group.MapGet("/staged-sources/status", (StagedSourceReleaseTracker tracker) => Results.Ok(tracker.Get()))
            .WithName("GetStagedSourceReleaseStatus")
            .WithSummary("Get the current staged-source release snapshot. Keeps the last completed result until a new run starts.")
            .RequireAdmin();

        return app;
    }

    internal static IResult StartStagedSourceRelease(
        JobManager jobManager,
        IServiceScopeFactory scopeFactory,
        StagedSourceReleaseTracker tracker,
        Guid ownerUserId,
        ILoggerFactory loggerFactory)
    {
        if (jobManager.GetStepSnapshot(JobType.Purge).Status == "Running")
            return Results.Conflict(new { message = "A purge is running. Wait for it to finish before releasing staged sources." });

        if (!tracker.TryStart("manual", out var jobId, out var cancellationToken))
            return Results.Conflict(new { message = "A staged-source release is already running. Wait for it to finish." });

        var logger = loggerFactory.CreateLogger("MusicHoarder.Api.Download.StagedSourceRelease");

        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<StagedSourceReleaseService>();
                await service.ReleaseAsync(ownerUserId, cancellationToken);
                tracker.Complete();
            }
            catch (OperationCanceledException)
            {
                tracker.Cancelled();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Staged-source release {JobId} failed", jobId);
                tracker.Fail(ex.Message);
            }
        });

        return Results.Accepted("/api/enrichment/staged-sources/status", new { jobId });
    }

    /// <summary>
    /// Re-stamps every linked wishlist download owned by <paramref name="ownerId"/> from its
    /// authoritative <see cref="WishlistItem"/> identity — both the on-disk file (durable against a
    /// future re-scan that re-reads tags) and the DB row — then resets enrichment/build and enqueues
    /// each batch for re-enrichment as it completes (so progress shows on the status stream).
    /// Filters by <paramref name="ownerId"/> with <c>IgnoreQueryFilters</c> so it works the same in a
    /// request scope or a detached background scope (which has no current-user context). Idempotent.
    /// Also backfills the item's cover art into artless files, so it heals downloads that predate the
    /// downloader embedding artwork. Returns (requeued count, file-tags-rewritten count).
    /// </summary>
    internal static async Task<(int Requeued, int FileStamped)> RestampWishlistDownloadsAsync(
        MusicHoarderDbContext db,
        Guid ownerId,
        IDownloadArtworkEmbedder artworkEmbedder,
        Action<IReadOnlyList<int>> enqueue,
        ILogger logger,
        CancellationToken ct,
        Assets.AudioAssetRegistry? assetRegistry = null)
    {
        // Map each linked song to its WishlistItem identity (a song satisfies at most one item via the
        // unique (owner, track) index; if several point at the same song, any is fine).
        var identities = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.OwnerUserId == ownerId && w.DownloadedSongId != null)
            .Select(w => new { SongId = w.DownloadedSongId!.Value, w.Artist, w.Title, w.Album, w.Isrc, w.AlbumArt })
            .ToListAsync(ct);
        var identityLookup = identities
            .GroupBy(x => x.SongId)
            .ToDictionary(g => g.Key, g => g.First());

        if (identityLookup.Count == 0)
            return (0, 0);

        var totalRequeued = 0;
        var fileStamped = 0;

        // Page in batches so a ~2.6k-song run doesn't build one giant change-tracker graph, and enqueue
        // each batch as it completes so /api/enrichment/status reflects progress during the long run.
        foreach (var chunk in identityLookup.Keys.Chunk(200))
        {
            var songs = await db.Songs
                .IgnoreQueryFilters()
                .Include(s => s.ProviderAttempts)
                .Where(s => chunk.Contains(s.Id) && s.OwnerUserId == ownerId
                    && s.DeletedAtUtc == null && !s.IsManuallyApproved)
                .ToListAsync(ct);

            var candidates = new List<(SongMetadata Song, string Artist, string Title, string? Album, string? Isrc, string? AlbumArt, string? ResolvedAlbum)>();
            foreach (var song in songs)
            {
                if (!identityLookup.TryGetValue(song.Id, out var id))
                    continue;
                if (string.IsNullOrWhiteSpace(id.Artist) && string.IsNullOrWhiteSpace(id.Title))
                    continue; // nothing authoritative to stamp

                // An album-less item (a pasted YouTube video predating the single-naming rule) is
                // filed as a single named after the track — this is also what heals a download that
                // already landed in a shared "Unknown Album" folder. File and DB get the same value.
                var album = DownloadTagWriter.ResolveAlbum(id.Album, id.Title);
                candidates.Add((song, id.Artist, id.Title, id.Album, id.Isrc, id.AlbumArt, album));
            }

            if (candidates.Count == 0)
                continue;

            // A stored audio asset is never written to: its bytes are its name, and other songs may
            // play it. Take ClaimAsync once per chunk to batch-check active assets and reserve the
            // remaining paths in memory so adoption and hosted builds skip them while tag writes and
            // HTTP artwork downloads run completely lock-free.
            var unstoredSongIds = new HashSet<int>();
            IDisposable restampReservation;
            using (await Assets.AudioAssetRegistry.ClaimAsync(ct))
            {
                var unlinkedCandidates = candidates
                    .Where(c => c.Song.AudioAssetId is null
                        && assetRegistry?.ContentStoreSha(c.Song.SourcePath) is null)
                    .ToList();

                var linkedNow = new HashSet<int>();
                var activeAssetPaths = new HashSet<string>(StringComparer.Ordinal);
                if (unlinkedCandidates.Count > 0)
                {
                    var candidateIds = unlinkedCandidates.Select(c => c.Song.Id).ToList();
                    linkedNow = (await db.Songs
                            .IgnoreQueryFilters()
                            .AsNoTracking()
                            .Where(s => candidateIds.Contains(s.Id) && s.AudioAssetId != null)
                            .Select(s => s.Id)
                            .ToListAsync(ct))
                        .ToHashSet();

                    var lookupPaths = unlinkedCandidates
                        .SelectMany(c => new[] { c.Song.SourcePath, Assets.AudioAssetRegistry.NormalizePath(c.Song.SourcePath) })
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                    activeAssetPaths = (await db.AudioAssets
                            .AsNoTracking()
                            .Where(a => a.PurgedAtUtc == null && lookupPaths.Contains(a.StoragePath))
                            .Select(a => a.StoragePath)
                            .ToListAsync(ct))
                        .Select(Assets.AudioAssetRegistry.NormalizePath)
                        .ToHashSet(StringComparer.Ordinal);
                }

                var pathsToReserve = new List<string>();
                foreach (var c in unlinkedCandidates)
                {
                    if (linkedNow.Contains(c.Song.Id))
                        continue;
                    if (activeAssetPaths.Contains(Assets.AudioAssetRegistry.NormalizePath(c.Song.SourcePath)))
                        continue;
                    unstoredSongIds.Add(c.Song.Id);
                    pathsToReserve.Add(c.Song.SourcePath);
                }

                restampReservation = Assets.AudioAssetRegistry.ReserveRestampPaths(pathsToReserve);
            }

            var batchRequeued = new List<int>();
            using (restampReservation)
            {
                foreach (var c in candidates)
                {
                    var song = c.Song;
                    var stored = !unstoredSongIds.Contains(song.Id);

                    // Rewrite the file tags (durable). Tolerant — a missing file (e.g. a prior build
                    // "file not found") still gets its DB identity fixed below.
                    if (!stored && DownloadTagWriter.Stamp(song.SourcePath, c.Artist, c.Title, c.ResolvedAlbum, c.Isrc, logger))
                        fileStamped++;

                    // Backfill cover art for files downloaded before the downloader embedded any (no-op
                    // when the file already has art, the item has no image, or the file is gone).
                    if (!stored && await artworkEmbedder.EmbedAsync(song.SourcePath, c.AlbumArt, ct))
                        song.HasCoverArt = true;

                    song.Artist = c.Artist.NullIfBlank();
                    song.Title = c.Title.NullIfBlank();
                    song.Album = c.ResolvedAlbum;
                    song.AlbumArtist = ArtistCreditNormalizer.GetPrimaryArtist(c.Artist);
                    song.Isrc = c.Isrc.NullIfBlank();

                    song.ResetEnrichment(restoreOriginal: false);
                    song.ResetLibraryBuild();
                    batchRequeued.Add(song.Id);
                }

                await db.SaveChangesAsync(ct);
            }

            if (batchRequeued.Count > 0)
            {
                enqueue(batchRequeued);
                totalRequeued += batchRequeued.Count;
            }
        }

        logger.LogInformation(
            "Re-stamped {Requeued} wishlist downloads ({FileStamped} file tags rewritten) and re-enqueued for enrichment",
            totalRequeued, fileStamped);

        return (totalRequeued, fileStamped);
    }

    private static async Task<int> EnqueueReadyAndRetryableAsync(
        MusicHoarderDbContext db,
        IEnrichmentOrchestrator orchestrator,
        EnrichmentPipelineChannel channel,
        string? label,
        CancellationToken ct)
    {
        var pendingIds = await db.Songs
            .AsNoTracking()
            .Where(s => !s.IsSynthetic)
            .WhereReadyForEnrichment()
            .Select(s => s.Id)
            .ToListAsync(ct);

        var retryIds = await EnrichmentQueries.RetryableSongIdsAsync(
            db, orchestrator, DateTime.UtcNow, ignoreQueryFilters: false, ct);

        var ids = pendingIds.Concat(retryIds).Distinct().ToList();
        channel.EnqueueRange(ids, label);
        return ids.Count;
    }

    /// <summary>
    /// The last path segment of a (relative or absolute) folder path, for a human-readable run
    /// label — e.g. "/music/Kanye West" → "Kanye West". Falls back to the raw path.
    /// </summary>
    internal static string FolderDisplayName(string path)
    {
        var trimmed = path.Replace('\\', '/').TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        var name = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
        return string.IsNullOrWhiteSpace(name) ? path : name;
    }

    /// <summary>The songs under a folder that a folder run may touch.</summary>
    internal static IQueryable<SongMetadata> FolderEnrichmentCandidates(MusicHoarderDbContext db, string prefix) =>
        db.Songs
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsManuallyApproved)
            .Where(s => s.SourcePath.StartsWith(prefix + "/"));

    /// <summary>
    /// Resolves a folder path (relative to the source root, as emitted by the directory tree, or an
    /// absolute source path) to the absolute, forward-slash-normalized prefix used to match
    /// <see cref="SongMetadata.SourcePath"/> values beneath it.
    /// </summary>
    internal static string ResolveFolderPrefix(string? sourceDirectory, string path)
    {
        static string Normalize(string? p) => (p ?? string.Empty).Replace('\\', '/').TrimEnd('/');

        var root = Normalize(sourceDirectory);
        var rel = Normalize(path);
        if (rel.Length == 0)
            return root;
        if (root.Length > 0 && rel.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            return rel;
        return root.Length == 0 ? rel : $"{root}/{rel}";
    }

    private static IResult StartPurge(
        string mode,
        JobManager jobManager,
        IServiceScopeFactory scopeFactory,
        PurgeStatusTracker tracker,
        Guid ownerUserId,
        ILoggerFactory loggerFactory,
        Func<IPipelinePurgeService, Guid, Guid, CancellationToken, Task<PurgeResult>> run)
    {
        if (!jobManager.TryStartJob(JobType.Purge, out var jobId, out var cancellationToken))
            return Results.Conflict(new { message = "A purge is already running. Wait for it to finish." });

        var logger = loggerFactory.CreateLogger("MusicHoarder.Api.Pipeline.PipelinePurge");

        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<IPipelinePurgeService>();
                await run(service, jobId, ownerUserId, cancellationToken);
                jobManager.SignalComplete(JobType.Purge, jobId);
            }
            catch (OperationCanceledException)
            {
                jobManager.SignalComplete(JobType.Purge, jobId, cancelled: true);
                tracker.Fail("Purge was cancelled.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Purge ({Mode}) failed", mode);
                jobManager.SignalFailed(JobType.Purge, jobId);
                tracker.Fail(ex.Message);
            }
        });

        return Results.Accepted("/api/enrichment/purge-status", new { jobId, mode });
    }

    private static IResult StreamProgress(
        HttpContext context,
        JobManager jobManager,
        ScanProgressTracker scanTracker,
        FingerprintProgressTracker fingerprintTracker,
        EnrichmentProgressTracker enrichmentTracker,
        LibraryBuilderProgressTracker buildTracker,
        DownloadProgressTracker downloadTracker,
        ICurrentUserAccessor currentUser)
    {
        var isAdmin = currentUser.User?.IsAdmin == true;
        context.Response.Headers.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers.Connection = "keep-alive";
        context.Response.Headers.Append("X-Accel-Buffering", "no");

        var ct = context.RequestAborted;

        async IAsyncEnumerable<string> StreamJson([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var wasRunning = false;
            var checkedAt = Stopwatch.GetTimestamp();
            while (!cancellationToken.IsCancellationRequested)
            {
                // The stream outlives authentication of the request. Re-check before sending more counters.
                if (Stopwatch.GetElapsedTime(checkedAt) >= ProgressSessionRecheckInterval)
                {
                    if (context.Items[AuthenticationMiddleware.SessionIdItemKey] is not Guid sessionId)
                        yield break;

                    var live = await context.RequestServices.GetRequiredService<IAuthService>()
                        .ResolveSessionsAsync([sessionId], cancellationToken);
                    if (live.Count == 0) yield break;
                    isAdmin = live[0].User.Role == UserRole.Admin;
                    checkedAt = Stopwatch.GetTimestamp();
                }

                var snapshot = isAdmin
                    ? ProgressSnapshotFactory.Create(
                        jobManager, scanTracker, fingerprintTracker, enrichmentTracker, buildTracker, downloadTracker)
                    : ProgressSnapshotFactory.Idle;
                yield return JsonSerializer.Serialize(snapshot, SseJsonOptions);

                if (snapshot.IsComplete && wasRunning)
                    yield break;

                if (!snapshot.IsComplete)
                    wasRunning = true;

                await Task.Delay(1000, cancellationToken);
            }
        }

        return Results.ServerSentEvents(StreamJson(ct));
    }

    internal static async Task<IResult> RebuildAlbum(
        string artist,
        string album,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        JobManager jobManager,
        IDirectoryAvailability availability,
        ICanonicalAlbumConsolidator consolidator,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(album))
            return Results.BadRequest(new { message = "artist and album are required." });

        if (options.Value.StorageMode != StorageMode.Hosted && !LibraryOwner.Owns(currentUser.UserId))
            return Results.Conflict(new { error = "folder_build_owner_only", message = "Folder-mode library builds only run for the library owner." });

        if (!availability.Current.CanBuild(options.Value.StorageMode))
            return Results.Conflict(new { message = "Source/destination directory is offline. Reconnect to your music library before rebuilding." });

        // First choice: consolidate against the multi-provider canonical tracklist — this heals
        // albums whose tracks were each enriched against a different release (split across year
        // folders, duplicate track numbers) by rewriting album title/year + track/disc number
        // and re-queuing the matched tracks. Falls through to a plain re-tag when there's no
        // canonical album for this group.
        if (options.Value.EnableCanonicalDrivenBuild)
        {
            var result = await consolidator.ConsolidateAsync(db, artist, album, ct);
            if (result.CanonicalFound)
            {
                await db.SaveChangesAsync(ct);

                // Wake the builder. If a build is already running it'll pick these up on its next
                // batch, so a 409 here isn't an error — the re-queue still stands.
                jobManager.TryStartJob(JobType.Build, out var consolidatedJobId, out _);

                return Results.Accepted("/api/enrichment/status", new
                {
                    artist,
                    album,
                    consolidated = true,
                    matched = result.Matched,
                    corrected = result.Corrected,
                    requeued = result.Requeued,
                    unmatched = result.Unmatched,
                    jobId = consolidatedJobId,
                });
            }
        }

        // Plain re-tag: re-queue this album's already-built tracks so the next build re-copies
        // and re-tags them in place with the current tag-writing logic (e.g. album-identity
        // reconciliation). Enrichment is untouched. Match by logical-album key rather than the
        // exact enriched strings: a split album's halves carry *different* Album/Year values,
        // so an exact match on the clicked half would silently miss the others — the
        // normalized key catches them all in one call. The per-user query filter scopes this
        // to the caller's library.
        //
        // Phase 1 narrows by NormalizedAlbumKey in SQL (never NormalizedArtistKey: AlbumGroupKey
        // folds collaborators and compilations) over a lightweight untracked projection; phase 2
        // loads tracked entities only for the matched IDs.
        var artistKey = AlbumGroupKey.ComputeArtistKey(artist);
        var albumKey = AlbumGroupKey.ComputeAlbumKey(album);
        var normalizedAlbumKey = TitleNormalizer.NormalizeForSearch(album);
        var candidates = await db.Songs
            .AsNoTracking()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsDuplicate)
            .Where(s => s.LibraryBuildStatus == LibraryBuildStatus.Done)
            .Where(s => s.Album != null && s.NormalizedAlbumKey == normalizedAlbumKey)
            .Select(s => new { s.Id, s.OwnerUserId, s.Album, s.AlbumArtist, s.Artist, s.IsCompilation })
            .ToListAsync(ct);
        var matchedIds = candidates
            .Where(s => AlbumGroupKey.For(s.OwnerUserId, s.Album, s.AlbumArtist, s.Artist, s.IsCompilation) is { } key
                && key.ArtistKey == artistKey
                && key.AlbumKey == albumKey)
            .Select(s => s.Id)
            .ToList();

        var songs = matchedIds.Count == 0
            ? []
            : await db.Songs
                .Where(s => matchedIds.Contains(s.Id))
                .ToListAsync(ct);

        foreach (var song in songs) song.RequeueForRetag();
        await db.SaveChangesAsync(ct);

        // Wake the builder. If a build is already running it'll pick these up on its next batch,
        // so a 409 here isn't an error — the re-queue still stands.
        jobManager.TryStartJob(JobType.Build, out var jobId, out _);

        return Results.Accepted("/api/enrichment/status", new { artist, album, requeued = songs.Count, jobId });
    }

    internal static async Task<IResult> GetStuckItems(
        MusicHoarderDbContext db,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct)
    {
        var max = options.Value.MaxLibraryBuildAttempts;

        var active = db.Songs
            .AsNoTracking()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsDuplicate)
            .ExcludingDemoTenant();

        var failedEnrichment = await active
            .Where(s => s.EnrichmentStatus == EnrichmentStatus.Failed)
            .OrderByDescending(s => s.EnrichmentLastAttemptedAtUtc)
            .ThenByDescending(s => s.Id)
            .Select(s => new FailedEnrichmentItemDto(
                s.Id,
                s.Title ?? s.FileName,
                s.Artist,
                s.Album,
                s.FileName,
                s.HasCoverArt,
                s.EnrichmentError,
                s.EnrichmentLastAttemptedAtUtc))
            .ToListAsync(ct);

        var quarantined = await active
            .Where(s => s.EnrichmentStatus == EnrichmentStatus.Matched)
            .Where(s => s.LibraryBuildStatus == LibraryBuildStatus.Failed && s.LibraryBuildAttempts >= max)
            .OrderByDescending(s => s.LibraryBuildLastAttemptedAtUtc)
            .ThenByDescending(s => s.Id)
            .Select(s => new QuarantinedBuildItemDto(
                s.Id,
                s.Title ?? s.FileName,
                s.Artist,
                s.Album,
                s.FileName,
                s.HasCoverArt,
                s.LibraryBuildError,
                s.LibraryBuildAttempts,
                s.LibraryBuildLastAttemptedAtUtc))
            .ToListAsync(ct);

        return Results.Ok(new StuckItemsResponse(failedEnrichment, quarantined));
    }

    private static async Task<IResult> RebuildQuarantinedEndpoint(
        HttpRequest httpRequest,
        MusicHoarderDbContext db,
        IDirectoryAvailability availability,
        JobManager jobManager,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct)
    {
        RebuildQuarantinedRequest? body = null;
        if (httpRequest.HasJsonContentType() && httpRequest.ContentLength != 0)
        {
            try
            {
                body = await httpRequest.ReadFromJsonAsync<RebuildQuarantinedRequest>(ct);
            }
            catch (System.Text.Json.JsonException)
            {
                return Results.BadRequest(new { message = "Invalid JSON request body." });
            }
        }

        return await RebuildQuarantined(body, db, availability, jobManager, options, ct);
    }

    internal static async Task<IResult> RebuildQuarantined(
        RebuildQuarantinedRequest? request,
        MusicHoarderDbContext db,
        IDirectoryAvailability availability,
        JobManager jobManager,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct)
    {
        var opts = options.Value;
        if (!availability.Current.CanBuild(opts.StorageMode))
            return Results.Conflict(new { message = "Source/destination directory is offline. Reconnect to your music library before rebuilding." });

        var max = opts.MaxLibraryBuildAttempts;
        var query = db.Songs
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsDuplicate)
            .ExcludingDemoTenant()
            .Where(s => s.EnrichmentStatus == EnrichmentStatus.Matched)
            .Where(s => s.LibraryBuildStatus == LibraryBuildStatus.Failed && s.LibraryBuildAttempts >= max);

        if (request?.SongIds is { Count: > 0 } ids)
            query = query.Where(s => ids.Contains(s.Id));

        var songs = await query.ToListAsync(ct);
        foreach (var song in songs)
            song.ResetLibraryBuild();

        if (songs.Count > 0)
            await db.SaveChangesAsync(ct);

        Guid? jobId = null;
        if (songs.Count > 0 && jobManager.TryStartJob(JobType.Build, out var startedJobId, out _))
            jobId = startedJobId;

        return Results.Ok(new { reset = songs.Count, jobId });
    }
}

public sealed record RebuildQuarantinedRequest(IReadOnlyList<int>? SongIds = null);

public sealed record FailedEnrichmentItemDto(
    int Id,
    string Title,
    string? Artist,
    string? Album,
    string FileName,
    bool HasCoverArt,
    string? EnrichmentError,
    DateTime? LastAttemptedAtUtc);

public sealed record QuarantinedBuildItemDto(
    int Id,
    string Title,
    string? Artist,
    string? Album,
    string FileName,
    bool HasCoverArt,
    string? LibraryBuildError,
    int LibraryBuildAttempts,
    DateTime? LastAttemptedAtUtc);

public sealed record StuckItemsResponse(
    IReadOnlyList<FailedEnrichmentItemDto> FailedEnrichment,
    IReadOnlyList<QuarantinedBuildItemDto> Quarantined);
