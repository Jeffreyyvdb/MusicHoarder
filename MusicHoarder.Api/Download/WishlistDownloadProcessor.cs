using MusicHoarder.Api.Common;
using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Download;

/// <summary>
/// The testable core of the wishlist downloader: processes one batch of Pending items against a
/// provided <see cref="MusicHoarderDbContext"/> and links already-downloaded items to their ingested
/// library song. The <see cref="DownloadBackgroundService"/> owns the loop/scoping and delegates here.
/// </summary>
public class WishlistDownloadProcessor(
    IEnumerable<IDownloadProvider> downloadProviders,
    DownloadProgressTracker progressTracker,
    IMusicVideoDownloader musicVideoDownloader,
    MusicVideoChannel musicVideoChannel,
    IDownloadArtworkEmbedder artworkEmbedder,
    AudioAssetRegistry assetRegistry,
    DownloadedSongRows songRows,
    IOptionsMonitor<MusicEnricherOptions> options,
    ILogger<WishlistDownloadProcessor> logger,
    IProviderRegistry? providerRegistry = null,
    StoredTrackReuse? storedTracks = null,
    RequestedTrackIdentity? trackIdentity = null)
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> AccountClaims = new();

    // Keep a removal or an import from racing the interval between selecting and marking an account's batch.
    // One lock per account: the worker claims one account's batch at a time, so other accounts never wait.
    internal static async Task<IDisposable> LockClaimsAsync(Guid ownerId, CancellationToken ct)
    {
        var gate = AccountClaims.GetOrAdd(ownerId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        return new SemaphoreRelease(gate);
    }

    /// <summary>
    /// How long finished downloads of a batch may wait to be recorded together. The first is recorded at
    /// once. Every group makes the pipeline look at the library and open pages refresh, so the number of
    /// groups follows the length of a run and not its number of songs.
    /// </summary>
    internal TimeSpan CommitInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Where providers write. The scanner skips folders whose name starts with a dot, so a download is
    /// never indexed from here; it reaches a scanned folder only through <see cref="DownloadPublication"/>.
    /// </summary>
    public static string StagingDirectory(MusicEnricherOptions options)
        => Path.Combine(options.DownloadDirectory, ".staging");

    /// <summary>
    /// Processes up to <see cref="MusicEnricherOptions.WishlistDownloadBatchSize"/> Pending items: skips
    /// exact already-owned tracks, downloads the rest via the resolved provider, and persists the resulting
    /// status transitions. Returns the number of items processed and how many produced a new file.
    /// <paramref name="take"/> lowers the batch size for a round shared between accounts.
    /// <paramref name="onPublished"/> hears of each group of files that reached its place while the rest of
    /// the batch is still being fetched.
    /// <para>
    /// The library owner's files become songs through the scan. Anyone else's get their song row here,
    /// linked in the save that marks the item Downloaded, and only while <see cref="DownloadOwners"/> still
    /// names them: a folder-mode download is built into the library owner's destination tree, so nobody
    /// else's request is claimed there.
    /// </para>
    /// </summary>
    public async Task<(int Processed, int Downloaded)> ProcessBatchAsync(
        MusicHoarderDbContext db, Guid ownerId, CancellationToken ct, int? take = null,
        Func<PublishedDownloads, Task>? onPublished = null)
    {
        var opts = options.CurrentValue;
        var hosted = opts.StorageMode == StorageMode.Hosted;
        var forLibraryOwner = LibraryOwner.Owns(ownerId);
        if (!forLibraryOwner && !await DownloadOwners.IsEligibleAsync(db, opts.StorageMode, ownerId, ct))
            return (0, 0);
        var destinationDir = StagingDirectory(opts);
        var batchSize = Math.Clamp(opts.WishlistDownloadBatchSize, 1, 500);
        if (take is { } share)
            batchSize = Math.Clamp(share, 1, batchSize);
        using var accountClaim = await LockClaimsAsync(ownerId, ct);
        var claimTime = DateTime.UtcNow;

        var batch = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.OwnerUserId == ownerId)
            .ExcludingDemoTenant()
            .Where(IsClaimableAt(claimTime))
            // Origin first: what the owner asked for is claimed strictly before album completion. This
            // has to be an explicit discriminator, not a timestamp — EF emits a plain ORDER BY DESC and
            // Postgres defaults to NULLS FIRST there, so a null SpotifyAddedAtUtc sorts to the *front*
            // (already true of Deezer-sourced rows). Relying on the timestamp would put background fill
            // ahead of the queue, and the EF in-memory provider orders nulls the other way, so a test
            // written against it would happily agree. Within an origin, fresh Pending rows go before
            // scheduled retries (Pending sorts below Failed).
            .OrderBy(WishlistItemOrigins.ClaimOrder)
            .ThenBy(w => w.Status)
            .ThenByDescending(w => w.SpotifyAddedAtUtc)
            .ThenBy(w => w.Id)
            .Take(batchSize)
            .ToListAsync(ct);

        if (batch.Count == 0) return (0, 0);

        // A Spotify-keyed item the match cache already calls InLibrary is owned. The cache has no row for a
        // track that just arrived, and a row may predate the song, so everything else is checked against
        // the library itself before it may download (OwnedWishlistTracks).
        var trackIds = batch.Where(w => w.SpotifyTrackId != null).Select(w => w.SpotifyTrackId!).ToList();
        var inLibrary = (int)ComparisonMatchStatus.InLibrary;
        var cachedOwned = await db.SpotifyTrackLibraryMatches
            .IgnoreQueryFilters()
            .Where(m => m.OwnerUserId == ownerId && trackIds.Contains(m.SpotifyTrackId) && m.MatchStatus == inLibrary)
            // A song removed since the cache was written is not owned any more.
            .Where(m => m.MatchedSongId == null
                || !db.Songs.IgnoreQueryFilters().Any(s => s.Id == m.MatchedSongId && s.DeletedAtUtc != null))
            .ToDictionaryAsync(m => m.SpotifyTrackId, m => m.MatchedSongId, ct);
        var foundOwned = await OwnedWishlistTracks.FindAsync(
            db, ownerId, [.. batch.Where(w => w.SpotifyTrackId is not { } sid || !cachedOwned.ContainsKey(sid))], ct);
        var keepers = await OwnedWishlistTracks.KeepersAsync(db, ownerId, [.. cachedOwned.Values.OfType<int>()], ct);
        int? Keeper(int? songId) => songId is { } id && keepers.TryGetValue(id, out var keeper) ? keeper : songId;

        var providers = await ResolveProvidersAsync(ct);
        var now = DateTime.UtcNow;

        // Partition: tracks with an exact in-library match are skipped (no download); the rest go out.
        var owned = new List<(WishlistItem Item, int? SongId)>();
        var toDownload = new List<WishlistItem>();
        foreach (var item in batch)
        {
            if (item.SpotifyTrackId is { } sid && cachedOwned.TryGetValue(sid, out var cachedSongId))
                owned.Add((item, Keeper(cachedSongId)));
            else if (foundOwned.TryGetValue(item.Id, out var songId))
                owned.Add((item, songId));
            else
                toDownload.Add(item);
        }

        foreach (var (item, songId) in owned)
        {
            item.Status = WishlistItemStatus.SkippedOwned;
            // Somebody picked the provider of an earlier download that is gone, not of this song.
            if (item.DownloadedSongId != songId && item.DownloadedFilePath is null)
                item.DownloadedFromPickedProvider = false;
            item.DownloadedSongId = songId;
            item.UpdatedAtUtc = now;
            progressTracker.IncrementSkipped();
        }

        // A SkippedOwned item links straight to an existing song without going through the linker, so
        // the intent has to be recomputed here too — this is how an album-fill track the owner later
        // likes on Spotify gets promoted to Explicit and appears in "My music". Persist the new links
        // first: the recompute reads them back from the store, so an in-flight DownloadedSongId would
        // be invisible and the song would stay AlbumFill.
        if (owned.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            await ApplyAcquisitionIntentAsync(db, ownerId, owned.Select(o => o.SongId).OfType<int>(), ct);
        }

        // When every download provider has been turned off at runtime, leave pending items untouched
        // (never mark them Downloading or NotFound, and never silently fall back to yt-dlp).
        if (toDownload.Count > 0 && providers.Count == 0)
        {
            logger.LogDebug("Skipping {Count} wishlist item(s): all download providers are disabled", toDownload.Count);
            return (owned.Count, 0);
        }

        var musicVideoEnabled = providerRegistry is null
            || await providerRegistry.IsEnabledAsync(ProviderModuleIds.MusicVideoYouTube, ct);

        // Surface in-flight work: persist Downloading before the (slow) fetch so the UI's Downloading
        // tab/badge reflects what's actually running, instead of items jumping straight to a terminal
        // state. A cancel or a crash leaves the unfinished ones Downloading until
        // ResetStaleDownloadingAsync reclaims them before the next run.
        if (toDownload.Count > 0)
        {
            if (!forLibraryOwner && !await DownloadOwners.IsEligibleAsync(db, opts.StorageMode, ownerId, ct))
                return (owned.Count, 0);
            foreach (var item in toDownload)
            {
                item.Status = WishlistItemStatus.Downloading;
                if (!forLibraryOwner)
                {
                    // Clear any path/link from a prior attempt so Downloading + DownloadedFilePath != null
                    // strictly identifies a download committed in Save #1 awaiting post-publish finalization.
                    item.DownloadedFilePath = null;
                    item.DownloadedSongId = null;
                }
                item.UpdatedAtUtc = now;
            }
            await db.SaveChangesAsync(ct);
        }

        accountClaim.Dispose();

        // Before the reuse check, which needs the length and ISRC an imported row lacks.
        if (trackIdentity is not null)
            await trackIdentity.FillAsync(toDownload, opts.DownloadConcurrency, ct);

        // A recording another library already stores is not downloaded again. The library owner is left out:
        // their songs come from the scan, never from here.
        var reusedCount = 0;
        var reported = await ReportedSources.FindAsync(db, ownerId, toDownload, replacementsOnly: !hosted, ct);
        if (hosted && !forLibraryOwner && storedTracks is not null && toDownload.Count > 0)
        {
            (var settled, reusedCount) = await storedTracks.ReuseAsync(db, ownerId, toDownload, reported, ct);
            toDownload.RemoveAll(item => settled.Contains(item.Id));
            for (var i = 0; i < reusedCount; i++)
                progressTracker.IncrementDownloaded();
        }

        // Downloads hit the network/disk only — no DB access — so the parallel section is EF-safe.
        // Parallel.ForEachAsync already bounds in-flight bodies to MaxDegreeOfParallelism, so no extra
        // semaphore is needed.
        var finished = Channel.CreateUnbounded<(WishlistItem Item, DownloadBatchEntry Entry)>();
        using var fetchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task FetchAsync()
        {
            if (hosted)
                Directory.CreateDirectory(destinationDir);
            await Parallel.ForEachAsync(
                toDownload,
                new ParallelOptions { MaxDegreeOfParallelism = opts.DownloadConcurrency, CancellationToken = fetchCts.Token },
                async (item, token) =>
                {
                    var req = new DownloadRequest(item.Artist, item.Title, item.Album, item.Isrc, item.DurationMs, destinationDir, item.SpotifyTrackId, item.SourceUrl, IsLibraryOwner: forLibraryOwner,
                        RejectedSourceIds: reported.GetValueOrDefault(item.Id)?.SourceIds);
                    // Provider chain: fall through to the next provider on NotFound, and also when the
                    // provider itself could not be reached (down / mid-redeploy) — remembering the
                    // first such provider so the item can be offered to it again later. A transient
                    // Error from a reachable provider stops the chain, so a flaky first provider can't
                    // silently burn the fallback's quota; the item is retried with backoff instead.
                    // When the user explicitly picked a provider (e.g. "yt-dlp" via source picker),
                    // try that provider first.
                    var orderedProviders = OrderProvidersForItem(providers, item.PreferredDownloadProvider);
                    var result = DownloadResult.Missing("no download provider configured");
                    if (reported.GetValueOrDefault(item.Id) is { Providers.Count: > 0 } wrong)
                    {
                        // A source picked by hand is asked again all the same.
                        orderedProviders = [.. orderedProviders.Where(p => !wrong.Providers.Contains(p.Name)
                            || string.Equals(p.Name, item.PreferredDownloadProvider?.Trim(), StringComparison.OrdinalIgnoreCase))];
                        result = DownloadResult.Missing("No other source has this track.");
                    }
                    var providerName = orderedProviders.Count > 0 ? orderedProviders[0].Name : "";
                    string? unavailableProvider = null;
                    string? unavailableError = null;
                    var attempts = new List<WishlistProviderAttempt>(orderedProviders.Count);
                    AudioFileFacts? staged = null;
                    foreach (var candidate in orderedProviders)
                    {
                        providerName = candidate.Name;
                        result = await candidate.DownloadAsync(req, token);
                        ct.ThrowIfCancellationRequested();
                        if (result is { Success: true, FilePath: { } path })
                        {
                            // Refresh mtime right away so recovery's age cutoff measures when this file
                            // arrived in staging, even if a provider kept an old upstream timestamp and
                            // tag stamping below fails.
                            DownloadPublication.TouchNow(path);
                            // Stamp the authoritative Spotify identity onto the file so the scanner reads it as
                            // the source identity (instead of the downloader's native YouTube tags). Disk-only,
                            // so it stays inside the DB-free parallel section. Tolerant: a stamp failure leaves
                            // the download intact and just falls back to whatever tags the file carries.
                            // ResolveAlbum: an item that reached the downloader without an album (a pasted
                            // YouTube video) is filed as a single named after the track — a blank ALBUM tag
                            // is what routes a build into a shared "Unknown Album" folder.
                            DownloadTagWriter.Stamp(
                                path, item.Artist, item.Title,
                                DownloadTagWriter.ResolveAlbum(item.Album, item.Title), result.Isrc ?? item.Isrc, logger);
                            // Give the file the artwork of the identity it was requested for (Spotify album
                            // image / YouTube thumbnail). yt-dlp embeds nothing, and the build's cover pass
                            // searches the external providers by album — which finds nothing for a one-off
                            // single. Network + disk only, and never fails the download.
                            await artworkEmbedder.EmbedAsync(path, item.AlbumArt, token);
                            // Hosted storage: hash the finished file here, in parallel; storing it needs the database.
                            if (hosted)
                            {
                                try
                                {
                                    staged = await assetRegistry.ReadAsync(path, token);
                                }
                                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                                {
                                    logger.LogWarning(ex, "Could not hash hosted download {Path}", Logging.LogSanitizer.ForLog(path));
                                    // The item is retried with a fresh download; this copy would never be read.
                                    TryDelete(path);
                                }
                            }
                            // The reported file again, under another id: the next source may have a different one.
                            if (staged is not null && reported.GetValueOrDefault(item.Id)?.Files.Contains(staged.Sha256) == true)
                            {
                                TryDelete(staged.Path);
                                staged = null;
                                result = DownloadResult.Missing("The source delivered the reported file again.");
                            }
                        }
                        var attemptStatus = result.Success ? "Succeeded"
                            : result.Unavailable ? "Unavailable"
                            : result.NotFound ? "NotFound"
                            : "Failed";
                        attempts.Add(new WishlistProviderAttempt(
                            candidate.Name,
                            attemptStatus,
                            result.Success ? null : result.Error));
                        if (result.Unavailable && unavailableProvider is null)
                        {
                            unavailableProvider = candidate.Name;
                            unavailableError = result.Error;
                        }
                        if (!result.FallsThrough)
                            break;
                    }
                    // Companion music video: a second yt-dlp fetch, pinned to the exact video the audio
                    // came from when the audio provider knows it (SourceId), else the item's pasted
                    // YouTube URL, else a search. The pin is provenance (not explicit), so an
                    // audio-only source upload gets swapped for a real music video by search. Network/
                    // disk only, so it stays in the DB-free section. A video failure never fails the
                    // item — the audio is the product. The item's own import-dialog choice overrides
                    // the server default in both directions. Music videos are the library owner's alone.
                    MusicVideoDownloadResult? video = null;
                    if (musicVideoEnabled && LibraryOwner.Owns(item.OwnerUserId)
                        && (item.DownloadMusicVideo ?? opts.DownloadMusicVideos) && result.Success)
                        video = await musicVideoDownloader.DownloadAsync(
                            new MusicVideoFetchRequest(
                                result.SourceId ?? item.SourceUrl, PinIsExplicit: false,
                                item.Artist, item.Title, item.DurationMs),
                            token);
                    // Anyone else's song row is built from these tags, read while the file is still in
                    // staging: once stored it is only parked under a hidden name until the item is saved.
                    SongMetadata? read = null;
                    if (staged is not null && !forLibraryOwner)
                        read = await songRows.ReadAsync(staged.Path, token);
                    ct.ThrowIfCancellationRequested();
                    finished.Writer.TryWrite((item, new DownloadBatchEntry(
                        result, providerName, unavailableProvider, unavailableError, attempts, video, staged, read)));
                });
        }

        if (toDownload.Count == 0)
            return (batch.Count, reusedCount);

        // The fetches run beside this loop, which alone touches the context. A finished download is kept
        // whatever ends the batch, so recording it is not cancellable.
        var downloadedCount = reusedCount;
        var waiting = toDownload.ToHashSet();
        var fetching = Task.Run(async () =>
        {
            try { await FetchAsync(); }
            finally { finished.Writer.Complete(); }
        }, CancellationToken.None);
        try
        {
            while (await finished.Reader.WaitToReadAsync(CancellationToken.None))
            {
                var results = new Dictionary<int, DownloadBatchEntry>();
                var group = new List<WishlistItem>();
                while (finished.Reader.TryRead(out var next))
                {
                    group.Add(next.Item);
                    results[next.Item.Id] = next.Entry;
                }

                var published = await CommitAsync(db, ownerId, forLibraryOwner, group, results, opts);
                downloadedCount += published;
                waiting.ExceptWith(group);

                // What this group saved may change before the next one: a song is removed, a stored file
                // purged. The next group reads it again.
                db.ChangeTracker.Clear();
                foreach (var item in waiting)
                    db.Entry(item).State = EntityState.Unchanged;

                if (published > 0 && onPublished is not null)
                    await onPublished(new PublishedDownloads(
                        forLibraryOwner,
                        [.. group.Where(i => i.Status == WishlistItemStatus.Downloaded).Select(i => i.DownloadedFilePath).OfType<string>()]));
                if (waiting.Count > 0)
                {
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(fetchCts.Token);
                    await Task.WhenAny(fetching, Task.Delay(CommitInterval, waitCts.Token));
                    await waitCts.CancelAsync();
                }
            }
        }
        catch
        {
            // Report this error, not the cancellation it causes in the fetches.
            await fetchCts.CancelAsync();
            await fetching.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }

        await fetching;
        return (batch.Count, downloadedCount);
    }

    /// <summary>
    /// Records finished downloads and puts their files where a scan finds them, in that order. Returns how
    /// many produced a new file.
    /// </summary>
    private async Task<int> CommitAsync(
        MusicHoarderDbContext db, Guid ownerId, bool forLibraryOwner, List<WishlistItem> group,
        Dictionary<int, DownloadBatchEntry> results, MusicEnricherOptions opts)
    {
        var finishedAt = DateTime.UtcNow;
        var downloadedCount = 0;
        var parked = new List<(WishlistItem Item, string Path)>();
        var memberToFinalize = new List<(WishlistItem Item, string Path, SongMetadata Read)>();

        // For library-owner retries that land on the same bytes as a previously removed song, clear the
        // stale link to the soft-deleted row in Save #1 so HeldPathsForOthers sees an unlinked owner claim
        // and the fast scan revives the row even while another account holds the same file.
        var deletedPreviousSongIds = new HashSet<int>();
        if (forLibraryOwner)
        {
            var prevSongIds = group
                .Where(i => i.DownloadedSongId is not null && results[i.Id].Result.Success)
                .Select(i => i.DownloadedSongId!.Value)
                .Distinct()
                .ToList();
            if (prevSongIds.Count > 0)
            {
                deletedPreviousSongIds = (await db.Songs
                        .IgnoreQueryFilters()
                        .Where(s => prevSongIds.Contains(s.Id) && s.DeletedAtUtc != null)
                        .Select(s => s.Id)
                        .ToListAsync(CancellationToken.None))
                    .ToHashSet();
            }
        }

        if (opts.StorageMode == StorageMode.Hosted)
            return await CommitHostedAsync(
                db, ownerId, forLibraryOwner, group, results, deletedPreviousSongIds, opts, finishedAt);

        var destinationDir = StagingDirectory(opts);
        foreach (var item in group)
        {
            var (result, providerName, unavailableProvider, unavailableError, attempts, video, staged, read) = results[item.Id];
            item.DownloadProvider = providerName;
            item.UpdatedAtUtc = finishedAt;

            string? filePath = null;
            if (result.Success && result.FilePath is not null)
            {
                if (staged is not null && !forLibraryOwner && read is null)
                {
                    TryDelete(staged.Path);
                    item.SetProviderAttempts(attempts);
                    item.MarkFailed("The downloaded file could not be read.", opts.WishlistDownloadRetryBaseMinutes, opts.WishlistDownloadMaxAttempts, finishedAt);
                    progressTracker.IncrementFailed();
                    continue;
                }

                var placed = ParkInDownloadRoot(result.FilePath, destinationDir, opts.DownloadDirectory);
                if (placed is not { } place)
                {
                    item.SetProviderAttempts(attempts);
                    item.MarkFailed("The download could not be moved into place.", opts.WishlistDownloadRetryBaseMinutes, opts.WishlistDownloadMaxAttempts, finishedAt);
                    progressTracker.IncrementFailed();
                    continue;
                }
                filePath = NormalizePath(place.Path);
                if (place.Parked)
                    parked.Add((item, filePath));
            }

            if (result.Success && filePath is not null)
            {
                ApplyDownloadedItem(
                    item, result, unavailableProvider, video, filePath, read,
                    forLibraryOwner, deletedPreviousSongIds, memberToFinalize, ref downloadedCount);
            }
            else
            {
                ApplyFailedItem(item, result, providerName, unavailableProvider, unavailableError, attempts, opts, finishedAt);
            }
        }

        // Not cancellable once files have been moved out of staging, and we intentionally do not
        // discard parked files if this save throws: a save failure can be ambiguous (committed in
        // Postgres before the client saw the ack), and in Hosted mode a .part path is shared by
        // hash across overlapping processes. Parked files stay hidden from scans; recovery either
        // publishes them (if committed) or sweeps them once AbandonedAfter elapses.
        await db.SaveChangesAsync(CancellationToken.None);

        // Only now may the files appear where a scan finds them. Not cancellable: once the items are
        // saved, a file still parked is published by the next RecoverParkedDownloads instead.
        var failedPaths = new HashSet<string>(StringComparer.Ordinal);
        var unpublishedOwner = PublishParked(parked, opts, finishedAt, failedPaths);

        // Finalize non-owner rows only after their audio file is published on disk.
        downloadedCount += await FinalizeMemberDownloadsAsync(
            db, ownerId, memberToFinalize, failedPaths, File.Exists, opts, finishedAt);

        if (failedPaths.Count > 0 || memberToFinalize.Count > 0)
            await db.SaveChangesAsync(CancellationToken.None);
        return downloadedCount - unpublishedOwner;
    }

    private sealed record DownloadBatchEntry(
        DownloadResult Result,
        string ProviderName,
        string? UnavailableProvider,
        string? UnavailableError,
        IReadOnlyList<WishlistProviderAttempt> Attempts,
        MusicVideoDownloadResult? Video,
        AudioFileFacts? Staged,
        SongMetadata? Read);

    private static IReadOnlyList<IDownloadProvider> OrderProvidersForItem(
        IReadOnlyList<IDownloadProvider> providers, string? preferredProvider)
    {
        if (string.IsNullOrWhiteSpace(preferredProvider) || providers.Count <= 1)
            return providers;

        var preferred = providers.FirstOrDefault(p =>
            string.Equals(p.Name, preferredProvider.Trim(), StringComparison.OrdinalIgnoreCase));
        if (preferred is null || ReferenceEquals(preferred, providers[0]))
            return providers;

        var reordered = new List<IDownloadProvider>(providers.Count) { preferred };
        foreach (var provider in providers)
        {
            if (!ReferenceEquals(provider, preferred))
                reordered.Add(provider);
        }
        return reordered;
    }

    private readonly record struct PreparedHostedItem(
        string StoredPath,
        bool Parked,
        bool ParkFailed,
        bool ExistingVerified);

    /// <summary>
    /// Commits hosted downloads while holding <see cref="AudioAssetRegistry.ClaimAsync"/> only
    /// for the short metadata transitions: pre-verification (<see cref="AudioAssetRegistry.StillHoldsAsync"/>),
    /// file parking (<see cref="DownloadPublication.Park"/>), duplicate staged deletion, and publication
    /// (<see cref="DownloadPublication.Publish"/>) all execute outside the global lock.
    /// </summary>
    private async Task<int> CommitHostedAsync(
        MusicHoarderDbContext db,
        Guid ownerId,
        bool forLibraryOwner,
        List<WishlistItem> group,
        Dictionary<int, DownloadBatchEntry> results,
        HashSet<int> deletedPreviousSongIds,
        MusicEnricherOptions opts,
        DateTime finishedAt)
    {
        var stagedToDelete = new List<string>();
        var candidateEntries = new List<(WishlistItem Item, AudioFileFacts Staged)>();
        foreach (var item in group)
        {
            var entry = results[item.Id];
            if (!entry.Result.Success || entry.Result.FilePath is null || entry.Staged is null)
                continue;
            if (!forLibraryOwner && entry.Read is null)
            {
                TryDelete(entry.Staged.Path);
                continue;
            }
            candidateEntries.Add((item, entry.Staged));
        }

        // 1. Pre-query existing AudioAssets and verify in-place files outside Claims (using HashAsync).
        var candidateShas = candidateEntries
            .Select(e => e.Staged.Sha256)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var existingSnapshot = candidateShas.Count > 0
            ? await db.AudioAssets
                .AsNoTracking()
                .Where(a => a.PurgedAtUtc == null && candidateShas.Contains(a.Sha256))
                .Select(a => new { a.Sha256, a.StoragePath })
                .ToListAsync(CancellationToken.None)
            : [];
        var verifiedStorage = await assetRegistry.VerifyStorageAsync(
            existingSnapshot.Select(a => (a.StoragePath, a.Sha256)),
            opts.DownloadConcurrency,
            CancellationToken.None);
        var existingBySha = existingSnapshot.ToDictionary(a => a.Sha256, a => a.StoragePath, StringComparer.Ordinal);

        // 2. Park new files in the content store outside Claims.
        var publishedContentPaths = new HashSet<string>(StringComparer.Ordinal);
        var parkedThisBatch = new HashSet<string>(StringComparer.Ordinal);
        var prepared = new Dictionary<int, PreparedHostedItem>(candidateEntries.Count);

        foreach (var (item, staged) in candidateEntries)
        {
            var storedPath = assetRegistry.ContentPath(staged.Sha256, staged.Container);
            await AudioAssetRegistry.WaitForDeleteReservationAsync(storedPath, CancellationToken.None);
            if (existingBySha.TryGetValue(staged.Sha256, out var existingPath)
                && MayHoldDownload(existingPath, forLibraryOwner, opts)
                && !AudioAssetRegistry.IsDeleteReserved(existingPath)
                && verifiedStorage.GetValueOrDefault(existingPath))
            {
                // Keep staged.Path on disk until Claims confirms the existing asset was not purged.
                prepared[item.Id] = new PreparedHostedItem(storedPath, Parked: false, ParkFailed: false, ExistingVerified: true);
                continue;
            }

            if (File.Exists(storedPath))
            {
                publishedContentPaths.Add(storedPath);
                stagedToDelete.Add(staged.Path);
                prepared[item.Id] = new PreparedHostedItem(storedPath, Parked: false, ParkFailed: false, ExistingVerified: false);
                continue;
            }

            if (parkedThisBatch.Contains(storedPath))
            {
                stagedToDelete.Add(staged.Path);
                prepared[item.Id] = new PreparedHostedItem(storedPath, Parked: true, ParkFailed: false, ExistingVerified: false);
                continue;
            }

            try
            {
                DownloadPublication.Park(staged.Path, storedPath);
                parkedThisBatch.Add(storedPath);
                prepared[item.Id] = new PreparedHostedItem(storedPath, Parked: true, ParkFailed: false, ExistingVerified: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not store hosted download {Path}", Logging.LogSanitizer.ForLog(staged.Path));
                TryDelete(staged.Path);
                prepared[item.Id] = new PreparedHostedItem(storedPath, Parked: false, ParkFailed: true, ExistingVerified: false);
            }
        }

        // 3. Save #1 under Claims: batch-load AudioAssets, register/link metadata, and commit.
        var downloadedCount = 0;
        var parked = new List<(WishlistItem Item, string Path)>();
        var memberToFinalize = new List<(WishlistItem Item, string Path, SongMetadata Read)>();
        var deferredForPark = new List<(WishlistItem Item, DownloadBatchEntry Entry, string StoredPath, bool AlreadyParked)>();

        using (await AudioAssetRegistry.ClaimAsync(CancellationToken.None))
        {
            var knownAssets = await AudioAssetRegistry.FindManyAsync(db, candidateShas, CancellationToken.None);

            foreach (var item in group)
            {
                var entry = results[item.Id];
                var (result, providerName, unavailableProvider, unavailableError, attempts, video, staged, read) = entry;
                item.DownloadProvider = providerName;
                item.UpdatedAtUtc = finishedAt;

                if (result.Success && result.FilePath is not null)
                {
                    if (staged is not null && !forLibraryOwner && read is null)
                    {
                        item.SetProviderAttempts(attempts);
                        item.MarkFailed("The downloaded file could not be read.", opts.WishlistDownloadRetryBaseMinutes, opts.WishlistDownloadMaxAttempts, finishedAt);
                        progressTracker.IncrementFailed();
                        continue;
                    }

                    if (staged is null || !prepared.TryGetValue(item.Id, out var prep) || prep.ParkFailed)
                    {
                        item.SetProviderAttempts(attempts);
                        item.MarkFailed("The download could not be moved into place.", opts.WishlistDownloadRetryBaseMinutes, opts.WishlistDownloadMaxAttempts, finishedAt);
                        progressTracker.IncrementFailed();
                        continue;
                    }

                    string filePath;
                    if (knownAssets.TryGetValue(staged.Sha256, out var existing)
                        && existing is { PurgedAtUtc: null, Id: > 0 }
                        && MayHoldDownload(existing.StoragePath, forLibraryOwner, opts)
                        && !AudioAssetRegistry.IsDeleteReserved(existing.StoragePath)
                        // Another process may have deleted it since it was verified (UnusedFiles.DeleteAsync).
                        && File.Exists(existing.StoragePath)
                        && (verifiedStorage.GetValueOrDefault(existing.StoragePath)
                            || (assetRegistry.ContentStoreSha(existing.StoragePath) == existing.Sha256
                                && publishedContentPaths.Contains(existing.StoragePath))))
                    {
                        assetRegistry.TouchReferenced(existing);
                        if (prep.ExistingVerified)
                            stagedToDelete.Add(staged.Path);
                        filePath = NormalizePath(existing.StoragePath);
                    }
                    else if (prep.ExistingVerified
                        || AudioAssetRegistry.IsDeleteReserved(prep.StoredPath)
                        || (!prep.Parked && !File.Exists(prep.StoredPath)))
                    {
                        // Rare race: the file seen before the claim was purged and deleted (or is being deleted)
                        // since (a reported download, a finished upgrade, or an unused-file deletion). Store the
                        // staged copy after any active deletion reservation clears.
                        stagedToDelete.Remove(staged.Path);
                        deferredForPark.Add((item, entry, prep.StoredPath, prep.Parked));
                        continue;
                    }
                    else
                    {
                        assetRegistry.RegisterStoredAsset(db, knownAssets, staged, prep.StoredPath);
                        filePath = NormalizePath(prep.StoredPath);
                        if (prep.Parked)
                            parked.Add((item, filePath));
                    }

                    ApplyDownloadedItem(
                        item, result, unavailableProvider, video, filePath, read,
                        forLibraryOwner, deletedPreviousSongIds, memberToFinalize, ref downloadedCount);
                }
                else
                {
                    ApplyFailedItem(item, result, providerName, unavailableProvider, unavailableError, attempts, opts, finishedAt);
                }
            }

            await db.SaveChangesAsync(CancellationToken.None);
        }

        // 4. Handle any rare deferred items whose pre-verified asset was purged or delete-reserved mid-flight.
        if (deferredForPark.Count > 0)
        {
            // Wait outside ClaimAsync for any in-flight unused-file deletion on these paths to finish
            // unlinking and finalizing before we park/register and publish.
            await AudioAssetRegistry.WaitForDeleteReservationsAsync(
                deferredForPark.Select(d => d.StoredPath), CancellationToken.None);

            // Files are only deleted under the claim (or while delete-reserved), so hold it from the check to the save.
            using var assetClaim = await AudioAssetRegistry.ClaimAsync(CancellationToken.None);
            var deferredPrepared = new List<(WishlistItem Item, DownloadBatchEntry Entry, string StoredPath, bool Parked, bool Failed)>();
            foreach (var (item, entry, storedPath, alreadyParked) in deferredForPark)
            {
                var staged = entry.Staged!;
                if (alreadyParked)
                {
                    deferredPrepared.Add((item, entry, storedPath, Parked: true, Failed: false));
                }
                else if (File.Exists(storedPath) && !AudioAssetRegistry.IsDeleteReserved(storedPath))
                {
                    stagedToDelete.Add(staged.Path);
                    deferredPrepared.Add((item, entry, storedPath, Parked: false, Failed: false));
                }
                else
                {
                    try
                    {
                        DownloadPublication.Park(staged.Path, storedPath);
                        deferredPrepared.Add((item, entry, storedPath, Parked: true, Failed: false));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning(ex, "Could not store hosted download {Path}", Logging.LogSanitizer.ForLog(staged.Path));
                        TryDelete(staged.Path);
                        deferredPrepared.Add((item, entry, storedPath, Parked: false, Failed: true));
                    }
                }
            }

            var deferredShas = deferredPrepared
                .Where(d => !d.Failed)
                .Select(d => d.Entry.Staged!.Sha256)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var knownAssets = await AudioAssetRegistry.FindManyAsync(db, deferredShas, CancellationToken.None);

            foreach (var (item, entry, storedPath, isParked, failed) in deferredPrepared)
            {
                if (failed)
                {
                    item.MarkFailed("The download could not be moved into place.", opts.WishlistDownloadRetryBaseMinutes, opts.WishlistDownloadMaxAttempts, finishedAt);
                    progressTracker.IncrementFailed();
                    continue;
                }

                assetRegistry.RegisterStoredAsset(db, knownAssets, entry.Staged!, storedPath);
                var filePath = NormalizePath(storedPath);
                if (isParked)
                    parked.Add((item, filePath));

                ApplyDownloadedItem(
                    item, entry.Result, entry.UnavailableProvider, entry.Video, filePath, entry.Read,
                    forLibraryOwner, deletedPreviousSongIds, memberToFinalize, ref downloadedCount);
            }

            await db.SaveChangesAsync(CancellationToken.None);
        }

        // 5. Delete duplicate staged files and publish parked files outside Claims.
        foreach (var path in stagedToDelete)
            TryDelete(path);

        var failedPaths = new HashSet<string>(StringComparer.Ordinal);
        var unpublishedOwner = PublishParked(parked, opts, finishedAt, failedPaths);

        // 6. Save #2 under Claims: finalize non-owner song rows (with File.Exists checked lock-free).
        if (failedPaths.Count > 0 || memberToFinalize.Count > 0)
        {
            var memberFileExists = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var (_, filePath, _) in memberToFinalize)
            {
                if (!failedPaths.Contains(filePath) && !memberFileExists.ContainsKey(filePath))
                    memberFileExists[filePath] = File.Exists(filePath);
            }

            using (await AudioAssetRegistry.ClaimAsync(CancellationToken.None))
            {
                downloadedCount += await FinalizeMemberDownloadsAsync(
                    db, ownerId, memberToFinalize, failedPaths,
                    path => memberFileExists.GetValueOrDefault(path), opts, finishedAt);

                await db.SaveChangesAsync(CancellationToken.None);
            }
        }

        return downloadedCount - unpublishedOwner;
    }

    /// <summary>
    /// Whether a download may end at a file that is already registered at <paramref name="storagePath"/>.
    /// Not at a library copy: the scan never reads the library folder, so the library owner would get no song.
    /// A member's song sits in the content store only, where a path says nothing about whose it was. The bytes
    /// then go there, and the asset with them.
    /// </summary>
    private static bool MayHoldDownload(string storagePath, bool forLibraryOwner, MusicEnricherOptions opts)
        => SongOriginResolver.IsUnder(storagePath, NormalizePath(opts.ResolvedContentStoreDirectory))
            || (forLibraryOwner && !SongOriginResolver.IsUnder(storagePath, NormalizePath(opts.DestinationDirectory)));

    private async Task<int> FinalizeMemberDownloadsAsync(
        MusicHoarderDbContext db,
        Guid ownerId,
        List<(WishlistItem Item, string Path, SongMetadata Read)> memberToFinalize,
        HashSet<string> failedPaths,
        Func<string, bool> fileExists,
        MusicEnricherOptions opts,
        DateTime finishedAt)
    {
        var finalizedCount = 0;
        var intentGiven = new HashSet<SongMetadata>(ReferenceEqualityComparer.Instance);
        var stillFetching = await StillFetchingAsync(db, memberToFinalize.Select(m => m.Item));
        foreach (var (item, filePath, read) in memberToFinalize)
        {
            if (failedPaths.Contains(filePath) || stillFetching.GetValueOrDefault(item.Id) != filePath)
                continue;
            if (!fileExists(filePath))
            {
                item.DownloadedFilePath = null;
                item.DownloadedSourceId = null;
                item.MarkFailed("The download could not be moved into place.", opts.WishlistDownloadRetryBaseMinutes, opts.WishlistDownloadMaxAttempts, finishedAt);
                progressTracker.IncrementFailed();
                continue;
            }

            // The same bytes may have been stored earlier, in a file older than this download. The build
            // links a song only to a file with the modification time its row has.
            read.LastModifiedUtc = File.GetLastWriteTimeUtc(filePath);
            var ownSong = await songRows.EnsureAsync(db, ownerId, filePath, read, CancellationToken.None);
            var hasIntent = db.Entry(ownSong).State != EntityState.Added || !intentGiven.Add(ownSong);
            ownSong.AcquisitionIntent = IntentWithLink(hasIntent ? ownSong.AcquisitionIntent : null, item.Origin);
            item.Status = WishlistItemStatus.Downloaded;
            item.AttemptCount += 1;
            item.NextAttemptAtUtc = null;
            item.DownloadedSong = ownSong;
            item.LastError = null;
            item.UpdatedAtUtc = finishedAt;
            finalizedCount++;
            progressTracker.IncrementDownloaded();
        }

        return finalizedCount;
    }

    /// <summary>
    /// The path each request still being fetched is saved with. Read it under the asset claim: a report can
    /// have taken a request back since its path was saved, and its song must not come back then.
    /// </summary>
    private static Task<Dictionary<int, string?>> StillFetchingAsync(MusicHoarderDbContext db, IEnumerable<WishlistItem> items)
    {
        var ids = items.Select(i => i.Id).ToList();
        return db.WishlistItems
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(w => ids.Contains(w.Id) && w.Status == WishlistItemStatus.Downloading)
            .ToDictionaryAsync(w => w.Id, w => w.DownloadedFilePath, CancellationToken.None);
    }

    private void ApplyDownloadedItem(
        WishlistItem item,
        DownloadResult result,
        string? unavailableProvider,
        MusicVideoDownloadResult? video,
        string filePath,
        SongMetadata? read,
        bool forLibraryOwner,
        HashSet<int> deletedPreviousSongIds,
        List<(WishlistItem Item, string Path, SongMetadata Read)> memberToFinalize,
        ref int downloadedCount)
    {
        if (forLibraryOwner)
        {
            item.Status = WishlistItemStatus.Downloaded;
            item.AttemptCount += 1;
            item.NextAttemptAtUtc = null;
            // A retried item that fetched a different file — or re-fetched a song the owner removed —
            // drops its stale link so the fast scan recognizes a fresh owner claim.
            if (item.DownloadedFilePath != filePath
                || (item.DownloadedSongId is { } prevSongId && deletedPreviousSongIds.Contains(prevSongId)))
                item.DownloadedSongId = null;
            item.DownloadedFilePath = filePath;
            item.DownloadedSourceId = result.SourceId.Truncate(128);
            item.LastError = null;
            item.ProviderAttemptsJson = null;
            item.DownloadedFromPickedProvider = item.PreferredDownloadProvider is { } picked
                && picked.Equals(item.DownloadProvider, StringComparison.OrdinalIgnoreCase);
            item.PreferredDownloadProvider = null;
            // Delivered by a provider behind one that was down: remember which, so the upgrade
            // sweep offers this song to the preferred provider once it is reachable again.
            if (unavailableProvider is not null)
                item.FallbackFromProvider = unavailableProvider;
            if (video is { Success: true, FilePath: not null })
            {
                item.DownloadedVideoFilePath = NormalizePath(video.FilePath);
                item.DownloadedVideoYouTubeId = video.YouTubeVideoId;
                // Offset 0 by construction only when the audio was extracted from this very video.
                item.DownloadedVideoIsSameSource =
                    result.SourceId is not null && video.YouTubeVideoId == result.SourceId;
            }
            downloadedCount++;
            progressTracker.IncrementDownloaded();
        }
        else
        {
            // Non-owner downloads stay Downloading with DownloadedFilePath recorded until the file
            // is published on disk. Their song row is created only after publication succeeds, so
            // downstream workers never see a row before its audio exists, a failed publish never
            // creates or soft-deletes a song row, and the outstanding-request slot stays reserved.
            item.DownloadedFilePath = filePath;
            item.DownloadedSourceId = result.SourceId.Truncate(128);
            item.LastError = null;
            item.ProviderAttemptsJson = null;
            item.DownloadedFromPickedProvider = item.PreferredDownloadProvider is { } picked
                && picked.Equals(item.DownloadProvider, StringComparison.OrdinalIgnoreCase);
            item.PreferredDownloadProvider = null;
            if (unavailableProvider is not null)
                item.FallbackFromProvider = unavailableProvider;
            memberToFinalize.Add((item, filePath, read!));
        }
    }

    private void ApplyFailedItem(
        WishlistItem item,
        DownloadResult result,
        string providerName,
        string? unavailableProvider,
        string? unavailableError,
        IReadOnlyList<WishlistProviderAttempt> attempts,
        MusicEnricherOptions opts,
        DateTime finishedAt)
    {
        // The preferred provider stays: the retry must fetch the source that was picked, not whatever the
        // default order finds first. A finished download or a manual requeue clears it.
        item.SetProviderAttempts(attempts);

        if (unavailableProvider is not null)
        {
            // The chain ended without a file, but a provider was never reached — the down one might
            // well have had the track, so this is neither NotFound nor an attempt that counts towards
            // parking it. Wait and try again; longer when a later provider really failed, so its rate
            // limit or bot check is not hit again for every wanted song each base delay.
            // Preserve the unavailable provider's actual error rather than overwriting with "not reached".
            var laterProviderFailed = !result.FallsThrough;
            item.Defer(
                unavailableProvider,
                laterProviderFailed
                    ? $"{providerName} failed: {result.Error}"
                    : unavailableError ?? (result.Unavailable ? result.Error : "not reached"),
                opts.WishlistDownloadRetryBaseMinutes,
                laterProviderFailed ? opts.WishlistDownloadMaxAttempts - 1 : 1,
                finishedAt);
            progressTracker.IncrementFailed();
        }
        else if (!result.FallsThrough)
        {
            // A reachable provider tried and failed: counts as an attempt, retried with backoff.
            item.MarkFailed(result.Error, opts.WishlistDownloadRetryBaseMinutes, opts.WishlistDownloadMaxAttempts, finishedAt);
            progressTracker.IncrementFailed();
        }
        else
        {
            item.Status = WishlistItemStatus.NotFound;
            item.AttemptCount += 1;
            item.NextAttemptAtUtc = null;
            item.LastError = result.Error;
            progressTracker.IncrementNotFound();
        }
    }

    /// <summary>
    /// The intent a song has once one more item links to it, by <see cref="WishlistItemOrigins.IntentOf"/>:
    /// an album fill only while every link is one. <paramref name="current"/> is null for a song nothing
    /// has linked to yet.
    /// </summary>
    internal static SongAcquisitionIntent IntentWithLink(SongAcquisitionIntent? current, WishlistItemOrigin origin) =>
        current == SongAcquisitionIntent.Explicit
            ? SongAcquisitionIntent.Explicit
            : WishlistItemOrigins.IntentOf([origin]);

    /// <summary>
    /// One round of the worker: a batch shared between those of <paramref name="owners"/> with claimable
    /// requests and downloads left today (<see cref="DownloadRotation"/>,
    /// <see cref="MemberQuotas.DownloadsTodayAsync"/>), each account's share claimed in its own order and
    /// no bigger than what it has left. A single account takes the whole batch, as before there were others.
    /// </summary>
    public async Task<DownloadRoundResult> ProcessRoundAsync(
        MusicHoarderDbContext db, IReadOnlyList<Guid> owners, long round, CancellationToken ct,
        Func<PublishedDownloads, Task>? onPublished = null)
    {
        var batchSize = Math.Clamp(options.CurrentValue.WishlistDownloadBatchSize, 1, 500);
        var left = await DownloadsLeftTodayAsync(db, owners, ct);
        IReadOnlyList<(Guid OwnerId, int Take)> shares = owners.Count == 1
            ? left[owners[0]] > 0 ? [(owners[0], Math.Min(batchSize, left[owners[0]]))] : []
            : DownloadRotation.Shares(
                [.. (await ClaimableCountsAsync(db, owners, ct)).Select(c => (c.OwnerId, Math.Min(c.Claimable, left[c.OwnerId])))],
                batchSize, round);
        var result = new DownloadRoundResult();
        foreach (var (ownerId, take) in shares)
        {
            var (processed, downloaded) = await ProcessBatchAsync(db, ownerId, ct, take, onPublished);
            result = LibraryOwner.Owns(ownerId)
                ? result with { Processed = result.Processed + processed, DownloadedForLibraryOwner = result.DownloadedForLibraryOwner + downloaded }
                : result with { Processed = result.Processed + processed, DownloadedForOthers = result.DownloadedForOthers + downloaded };
        }
        return result;
    }

    /// <summary>How many requests a claim would take for each of <paramref name="owners"/> now.</summary>
    private static async Task<IReadOnlyList<(Guid OwnerId, int Claimable)>> ClaimableCountsAsync(
        MusicHoarderDbContext db, IReadOnlyList<Guid> owners, CancellationToken ct)
    {
        var ids = owners.ToList();
        var counts = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => ids.Contains(w.OwnerUserId))
            .ExcludingDemoTenant()
            .Where(IsClaimableAt(DateTime.UtcNow))
            .GroupBy(w => w.OwnerUserId)
            .Select(g => new { OwnerId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.OwnerId, g => g.Count, ct);
        return [.. owners.Select(id => (id, counts.GetValueOrDefault(id)))];
    }

    /// <summary>
    /// How many items a round would claim for <paramref name="ownerId"/> at most: its claimable rows,
    /// no more than it may still download today. The worker's idle loop counts work with it, so it
    /// neither starts a run no round would take nor sleeps through one a round would.
    /// </summary>
    public async Task<int> ClaimableCountAsync(MusicHoarderDbContext db, Guid ownerId, CancellationToken ct)
    {
        var left = (await DownloadsLeftTodayAsync(db, [ownerId], ct))[ownerId];
        if (left == 0) return 0;
        var claimable = (await ClaimableCountsAsync(db, [ownerId], ct))[0].Claimable;
        return Math.Min(claimable, left);
    }

    private async Task<Dictionary<Guid, int>> DownloadsLeftTodayAsync(
        MusicHoarderDbContext db, IReadOnlyList<Guid> owners, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var left = new Dictionary<Guid, int>(owners.Count);
        foreach (var ownerId in owners)
        {
            var holder = await QuotaHolder.OfAsync(db, ownerId, ct);
            left[ownerId] = (await MemberQuotas.DownloadsTodayAsync(db, options.CurrentValue, holder, now, ct)).Remaining;
        }
        return left;
    }

    /// <summary>
    /// Parks a download a provider wrote to staging beside its place in the download root. A provider
    /// that wrote somewhere else has already put its file where it stays.
    /// </summary>
    private (string Path, bool Parked)? ParkInDownloadRoot(string downloaded, string staging, string downloadRoot)
    {
        if (!SongOriginResolver.IsUnder(NormalizePath(downloaded), NormalizePath(staging)))
            return (downloaded, false);

        var finalPath = Path.Combine(downloadRoot, Path.GetRelativePath(staging, downloaded));
        try
        {
            DownloadPublication.Park(downloaded, finalPath);
            return (finalPath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not move download {Path} out of staging", Logging.LogSanitizer.ForLog(downloaded));
            try { File.Delete(downloaded); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return null;
        }
    }

    /// <summary>
    /// Publishes each unique parked path once; every item sharing a path that cannot be published fails
    /// and schedules a retry together. Returns how many library-owner items failed to publish.
    /// </summary>
    private int PublishParked(
        List<(WishlistItem Item, string Path)> parked,
        MusicEnricherOptions opts,
        DateTime now,
        HashSet<string> failedPaths)
    {
        var unpublishedOwner = 0;
        foreach (var group in parked.GroupBy(p => p.Path, StringComparer.Ordinal))
        {
            var path = group.Key;
            try
            {
                DownloadPublication.Publish(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (File.Exists(path))
                    continue;
                logger.LogWarning(ex, "Could not publish download {Path}", Logging.LogSanitizer.ForLog(path));
                failedPaths.Add(path);
                // Do not delete the parked file here: in Hosted mode another committed item can
                // share it, and if the follow-up save fails, recovery still needs it.
                foreach (var (item, _) in group)
                {
                    item.DownloadedFilePath = null;
                    item.DownloadedSourceId = null;
                    // The retry must fetch the source that was picked.
                    if (item.DownloadedFromPickedProvider)
                        item.PreferredDownloadProvider = item.DownloadProvider;
                    item.DownloadedFromPickedProvider = false;
                    if (LibraryOwner.Owns(item.OwnerUserId))
                    {
                        // Already counted as a download, and as an attempt.
                        item.AttemptCount -= 1;
                        progressTracker.DownloadedBecameFailed();
                        unpublishedOwner++;
                    }
                    else
                    {
                        progressTracker.IncrementFailed();
                    }
                    item.MarkFailed("The download could not be moved into place.", opts.WishlistDownloadRetryBaseMinutes, opts.WishlistDownloadMaxAttempts, now);
                }
            }
        }
        return unpublishedOwner;
    }

    /// <summary>
    /// Finishes what a crash between a batch's save and its publish/finalization left undone:
    /// publishes any parked file claimed by a committed download, finalizes committed non-owner
    /// downloads whose song rows have not been written yet (failing any whose audio vanished), and
    /// sweeps abandoned staging/parked leftovers older than <see cref="AbandonedAfter"/>.
    /// Returns how many non-owner downloads were finalized into song rows.
    /// </summary>
    public async Task<int> RecoverParkedDownloadsAsync(MusicHoarderDbContext db, CancellationToken ct)
    {
        var opts = options.CurrentValue;
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(opts.DownloadDirectory) && Directory.Exists(opts.DownloadDirectory))
            roots.Add(NormalizePath(opts.DownloadDirectory));
        var contentStore = opts.ResolvedContentStoreDirectory;
        if (!string.IsNullOrWhiteSpace(contentStore) && Directory.Exists(contentStore))
        {
            var normalizedStore = NormalizePath(contentStore);
            if (roots.All(r => !string.Equals(r, normalizedStore, StringComparison.Ordinal)
                && !SongOriginResolver.IsUnder(normalizedStore, r)))
                roots.Add(normalizedStore);
        }

        var staging = string.IsNullOrWhiteSpace(opts.DownloadDirectory) ? null : StagingDirectory(opts);
        var normalizedStaging = staging is null ? null : NormalizePath(staging);
        var cutoff = DateTime.UtcNow - AbandonedAfter;
        // AttributesToSkip = 0 is required on Linux: EnumerationOptions defaults to skipping Hidden,
        // and dot-files (.*.part, .*.part.tmp, dot-files in .staging) carry FileAttributes.Hidden on Unix.
        var allFiles = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
        };

        var parkedFiles = new List<(string HiddenPath, string FinalPath)>();
        foreach (var root in roots)
        {
            foreach (var file in Directory.EnumerateFiles(root, DownloadPublication.AnyParkedOrTempPattern, allFiles))
            {
                var normalized = NormalizePath(file);
                if (normalizedStaging is not null && SongOriginResolver.IsUnder(normalized, normalizedStaging))
                    continue;
                if (DownloadPublication.FinalPathFor(normalized) is { } finalPath)
                    parkedFiles.Add((normalized, finalPath));
                else if (DownloadPublication.IsParkTempFile(normalized))
                    TryDeleteIfAbandoned(normalized, cutoff);
            }
        }

        if (parkedFiles.Count > 0)
        {
            var claimedPaths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var chunk in parkedFiles.Select(p => p.FinalPath).Distinct(StringComparer.Ordinal).Chunk(500))
            {
                var found = await db.WishlistItems
                    .IgnoreQueryFilters()
                    .Where(w => (w.Status == WishlistItemStatus.Downloaded
                            || (w.Status == WishlistItemStatus.Downloading
                                && w.OwnerUserId != WellKnownUsers.OwnerId
                                && w.OwnerUserId != WellKnownUsers.DemoId))
                        && w.DownloadedFilePath != null
                        && chunk.Contains(w.DownloadedFilePath))
                    .Select(w => w.DownloadedFilePath!)
                    .Distinct()
                    .ToListAsync(ct);
                claimedPaths.UnionWith(found);
            }

            foreach (var (hiddenPath, finalPath) in parkedFiles)
            {
                if (claimedPaths.Contains(finalPath))
                {
                    var alreadyPublished = File.Exists(finalPath);
                    try
                    {
                        DownloadPublication.Publish(finalPath);
                        if (!alreadyPublished)
                            logger.LogInformation("Published parked download {Path}", Logging.LogSanitizer.ForLog(finalPath));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning(ex, "Could not publish parked download {Path}", Logging.LogSanitizer.ForLog(finalPath));
                    }
                }
                else
                {
                    TryDeleteIfAbandoned(hiddenPath, cutoff);
                }
            }
        }

        if (staging is not null && Directory.Exists(staging))
        {
            foreach (var file in Directory.EnumerateFiles(staging, "*", allFiles))
                TryDeleteIfAbandoned(file, cutoff);
        }

        // Reconcile committed non-owner downloads that never reached Save #2 (e.g. crash/lost ack after
        // Save #1 or after PublishParked, or a vanished .part file). Runs before ResetStaleDownloadingAsync
        // so these items are finalized or cleanly failed rather than reset to Pending with a stale path.
        var awaitingFinalization = await db.WishlistItems
            .IgnoreQueryFilters()
            .ExcludingDemoTenant()
            .Where(w => w.OwnerUserId != WellKnownUsers.OwnerId
                && w.Status == WishlistItemStatus.Downloading
                && w.DownloadedFilePath != null)
            .ToListAsync(ct);

        if (awaitingFinalization.Count == 0)
            return 0;

        // Publish parked files and read audio tags outside ClaimAsync so recovery never holds the
        // global lock across disk moves or TagLib reads. HeldPathsForOthers already protects these
        // paths because the WishlistItems are committed in Downloading with DownloadedFilePath set.
        foreach (var path in awaitingFinalization.Select(w => w.DownloadedFilePath!).Distinct(StringComparer.Ordinal))
        {
            if (!File.Exists(path) && File.Exists(DownloadPublication.HiddenPathFor(path)))
            {
                try
                {
                    DownloadPublication.Publish(path);
                    logger.LogInformation("Published parked download {Path}", Logging.LogSanitizer.ForLog(path));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "Could not publish parked download {Path}", Logging.LogSanitizer.ForLog(path));
                }
            }
        }

        var groups = awaitingFinalization
            .GroupBy(w => (w.OwnerUserId, Path: w.DownloadedFilePath!))
            .ToList();
        var preparedGroups = new List<(Guid OwnerId, string Path, List<WishlistItem> Items, bool Exists, SongMetadata? Read)>(groups.Count);
        foreach (var group in groups)
        {
            var (ownerId, path) = group.Key;
            var exists = File.Exists(path);
            SongMetadata? read = exists ? await songRows.ReadAsync(path, ct) : null;
            preparedGroups.Add((ownerId, path, group.ToList(), exists, read));
        }

        using var assetClaim = await AudioAssetRegistry.ClaimAsync(ct);
        var now = DateTime.UtcNow;
        var finalized = 0;

        var intentGiven = new HashSet<SongMetadata>(ReferenceEqualityComparer.Instance);
        var stillFetching = await StillFetchingAsync(db, awaitingFinalization);
        foreach (var (ownerId, path, claimed, exists, read) in preparedGroups)
        {
            var items = claimed.Where(w => stillFetching.GetValueOrDefault(w.Id) == path).ToList();
            if (items.Count == 0)
                continue;
            if (!exists)
            {
                foreach (var item in items)
                {
                    item.DownloadedFilePath = null;
                    item.DownloadedSourceId = null;
                    item.MarkFailed("The download could not be moved into place.", opts.WishlistDownloadRetryBaseMinutes, opts.WishlistDownloadMaxAttempts, now);
                }
                continue;
            }

            if (read is null)
            {
                foreach (var item in items)
                {
                    item.DownloadedFilePath = null;
                    item.DownloadedSourceId = null;
                    item.MarkFailed("The downloaded file could not be read.", opts.WishlistDownloadRetryBaseMinutes, opts.WishlistDownloadMaxAttempts, now);
                }
                continue;
            }

            var ownSong = await songRows.EnsureAsync(db, ownerId, path, read, CancellationToken.None);
            foreach (var item in items)
            {
                var hasIntent = db.Entry(ownSong).State != EntityState.Added || !intentGiven.Add(ownSong);
                ownSong.AcquisitionIntent = IntentWithLink(hasIntent ? ownSong.AcquisitionIntent : null, item.Origin);
                item.Status = WishlistItemStatus.Downloaded;
                item.AttemptCount += 1;
                item.NextAttemptAtUtc = null;
                item.DownloadedSong = ownSong;
                item.LastError = null;
                item.UpdatedAtUtc = now;
                finalized++;
            }
        }

        // An account deleted meanwhile took its requests along, and the other accounts' must still be saved.
        await db.SaveSkippingVanishedRowsAsync(CancellationToken.None);
        return finalized;
    }

    private void TryDeleteIfAbandoned(string file, DateTime cutoff)
    {
        try
        {
            if (File.GetLastWriteTimeUtc(file) < cutoff)
                File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete abandoned download {Path}", Logging.LogSanitizer.ForLog(file));
        }
    }

    private static readonly TimeSpan AbandonedAfter = TimeSpan.FromDays(1);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// The rows a download sweep may claim: everything Pending, plus Failed rows whose scheduled retry
    /// is due. A Failed row without a schedule is parked (attempt cap, or a legacy failure) and waits
    /// for a manual retry. Shared with <see cref="DownloadBackgroundService"/>'s pending count so the
    /// idle loop and the batch agree on what "work" is.
    /// </summary>
    public static System.Linq.Expressions.Expression<Func<WishlistItem, bool>> IsClaimableAt(DateTime now) =>
        w => w.Status == WishlistItemStatus.Pending
            || (w.Status == WishlistItemStatus.Failed && w.NextAttemptAtUtc != null && w.NextAttemptAtUtc <= now);

    /// <summary>
    /// The rows still on their way to a file: what <see cref="IsClaimableAt"/> takes now or later, plus
    /// the ones being fetched. A member's outstanding requests are counted with it
    /// (<see cref="MemberQuotas"/>).
    /// </summary>
    public static readonly System.Linq.Expressions.Expression<Func<WishlistItem, bool>> IsOutstanding =
        w => w.Status == WishlistItemStatus.Pending
            || w.Status == WishlistItemStatus.Downloading
            || (w.Status == WishlistItemStatus.Failed && w.NextAttemptAtUtc != null);

    /// <summary>
    /// Points the requests that fetched <paramref name="song"/> at the file it now plays, after its source
    /// moved from <paramref name="oldPath"/>. The old file can stay on disk for another account's song;
    /// a request still naming it would claim it for this library again once the song is removed and the
    /// link cleared. Does not save.
    /// </summary>
    public static async Task FollowMovedSongAsync(
        MusicHoarderDbContext db, SongMetadata song, string oldPath, CancellationToken ct)
    {
        // A path the column cannot hold would fail the save that moves the song. Such a request names no
        // file instead: it keeps its link, and a request without a path never claims a file. The column
        // counts characters, so a character outside the BMP counts once here too.
        var path = song.SourcePath.EnumerateRunes().Count() > WishlistItem.MaxPathLength ? null : song.SourcePath;
        var requests = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.OwnerUserId == song.OwnerUserId && w.DownloadedFilePath != null
                && (w.DownloadedFilePath == oldPath || w.DownloadedSongId == song.Id))
            .ToListAsync(ct);
        var now = DateTime.UtcNow;
        foreach (var request in requests.Where(w => w.DownloadedFilePath != path))
        {
            request.DownloadedFilePath = path;
            request.UpdatedAtUtc = now;
        }
    }

    /// <summary>
    /// Links Downloaded items to the library song the scanner created for their file (matching
    /// <see cref="SongMetadata.SourcePath"/> to <see cref="WishlistItem.DownloadedFilePath"/>). Also
    /// heals items whose previously-linked song was soft-deleted: re-links to a live song if the file
    /// was re-scanned, otherwise clears the now-dangling link (a soft-delete leaves the FK intact since
    /// the row isn't physically removed, so this is the only place the stale reference gets cleaned up).
    /// Returns how many were newly linked.
    /// </summary>
    public async Task<int> LinkDownloadedItemsAsync(MusicHoarderDbContext db, Guid ownerId, CancellationToken ct)
    {
        var unlinked = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.OwnerUserId == ownerId
                && w.Status == WishlistItemStatus.Downloaded
                && w.DownloadedFilePath != null
                && (w.DownloadedSongId == null
                    || (w.DownloadedSong != null && w.DownloadedSong.DeletedAtUtc != null)))
            .ToListAsync(ct);

        if (unlinked.Count == 0) return 0;

        var paths = unlinked.Select(w => w.DownloadedFilePath!).ToList();
        var songs = await db.Songs
            .IgnoreQueryFilters()
            .Where(s => s.OwnerUserId == ownerId && s.DeletedAtUtc == null && paths.Contains(s.SourcePath))
            .Select(s => new { s.Id, s.SourcePath })
            .ToListAsync(ct);
        var byPath = songs
            .GroupBy(s => s.SourcePath)
            .ToDictionary(g => g.Key, g => g.First().Id);

        var linked = 0;
        var changed = false;
        var now = DateTime.UtcNow;
        foreach (var item in unlinked)
        {
            if (item.DownloadedFilePath is { } p && byPath.TryGetValue(p, out var songId))
            {
                if (item.DownloadedSongId == songId) continue; // already linked to the live song
                item.DownloadedSongId = songId;
                item.UpdatedAtUtc = now;
                linked++;
                changed = true;
            }
            else if (item.DownloadedSongId != null)
            {
                // Was linked to a since-soft-deleted song and no live song exists at the path anymore —
                // drop the dangling link so the row reads "downloaded, not in library" instead of
                // pointing at an invisible song (and so it re-links if the file is re-scanned later).
                item.DownloadedSongId = null;
                item.UpdatedAtUtc = now;
                changed = true;
            }
        }

        if (changed)
        {
            await db.SaveChangesAsync(ct);
            if (linked > 0)
                logger.LogInformation("Linked {Count} downloaded wishlist items to library songs", linked);
        }

        if (linked > 0)
        {
            await ApplyAcquisitionIntentAsync(
                db, ownerId, unlinked.Select(w => w.DownloadedSongId).OfType<int>(), ct);
        }

        await PromoteDownloadedVideosAsync(db, unlinked, ct);

        return linked;
    }

    /// <summary>
    /// Promotes a video carried on a now-linked wishlist item into the song's
    /// <see cref="SongMusicVideo"/> row (<see cref="DownloadedVideoRow"/>), and queues an Align work
    /// item for it. Idempotent: a song that already has a video row is left alone.
    /// </summary>
    private async Task PromoteDownloadedVideosAsync(
        MusicHoarderDbContext db, List<WishlistItem> items, CancellationToken ct)
    {
        var candidates = items
            .Where(w => w.DownloadedSongId != null && w.DownloadedVideoFilePath != null)
            .GroupBy(w => w.DownloadedSongId!.Value)
            .Select(g => g.First())
            .ToList();
        if (candidates.Count == 0) return;

        var songIds = candidates.Select(w => w.DownloadedSongId!.Value).ToList();
        var existing = await db.SongMusicVideos
            .IgnoreQueryFilters()
            .Where(v => songIds.Contains(v.SongId))
            .ToDictionaryAsync(v => v.SongId, ct);

        var toAlign = new List<int>();
        var now = DateTime.UtcNow;
        foreach (var item in candidates)
        {
            var songId = item.DownloadedSongId!.Value;
            var row = existing.GetValueOrDefault(songId);
            if (row is { PurgedAtUtc: null }) continue;
            if (!File.Exists(item.DownloadedVideoFilePath!)) continue;

            var video = DownloadedVideoRow(item, now);
            video.SongId = songId;
            if (row is null)
                db.SongMusicVideos.Add(video);
            else
                row.Replace(video);
            // Every promoted video visits the worker: it fetches the YouTube thumbnail (the artless-
            // song cover fallback) and estimates the sync offset — the latter skipped for SameSource
            // rows, whose offset is exact by construction.
            toAlign.Add(songId);
        }

        if (db.ChangeTracker.HasChanges())
        {
            await db.SaveChangesAsync(ct);
            foreach (var songId in toAlign)
                musicVideoChannel.Enqueue(new MusicVideoWorkItem(songId, MusicVideoWorkKind.Align));
        }
    }

    /// <summary>
    /// The video row for an item's downloaded clip, not yet tied to a song. Same-source videos (audio
    /// extracted from that exact video) are Ready with offset 0 by construction; anything else starts
    /// <c>Unaligned</c> until an Align work item estimates the offset.
    /// </summary>
    internal static SongMusicVideo DownloadedVideoRow(WishlistItem item, DateTime now) => new()
    {
        FilePath = item.DownloadedVideoFilePath,
        YouTubeVideoId = item.DownloadedVideoYouTubeId,
        Status = MusicVideoStatus.Ready,
        SyncOffsetMs = 0,
        SyncSource = item.DownloadedVideoIsSameSource
            ? MusicVideoSyncSource.SameSource
            : MusicVideoSyncSource.Unaligned,
        FetchedAtUtc = now,
    };

    /// <summary>
    /// Recomputes <see cref="SongMetadata.AcquisitionIntent"/> for the given songs from every wishlist
    /// item pointing at them, by <see cref="WishlistItemOrigins.IntentOf"/>. The index sets the same
    /// column, by the same rule, on a row it creates or revives for a claimed download, and the download
    /// save on another account's rows (<see cref="IntentWithLink"/>), since it links them itself.
    /// <para>
    /// <b>Explicit is absorbing.</b> A song is AlbumFill only when <em>every</em> link is an album-fill
    /// item; one <see cref="WishlistItemOrigin.UserRequested"/> link makes it Explicit and it never goes
    /// back. That single rule covers the case that matters: an album-fill track the owner later likes on
    /// Spotify gets a second, user-requested wishlist row, and the song moves into "My music" the moment
    /// the owner expresses intent — no special-casing anywhere.
    /// </para>
    /// </summary>
    private static async Task ApplyAcquisitionIntentAsync(
        MusicHoarderDbContext db, Guid ownerId, IEnumerable<int> songIds, CancellationToken ct)
    {
        var ids = songIds.Distinct().ToList();
        if (ids.Count == 0) return;

        var links = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.OwnerUserId == ownerId && w.DownloadedSongId != null && ids.Contains(w.DownloadedSongId!.Value))
            .Select(w => new { SongId = w.DownloadedSongId!.Value, w.Origin })
            .ToListAsync(ct);

        if (links.Count == 0) return;

        var intentBySong = links
            .GroupBy(l => l.SongId)
            .ToDictionary(g => g.Key, g => WishlistItemOrigins.IntentOf(g.Select(l => l.Origin)));

        var songs = await db.Songs
            .IgnoreQueryFilters()
            .Where(s => s.OwnerUserId == ownerId && intentBySong.Keys.Contains(s.Id))
            .ToListAsync(ct);

        // Songs with no wishlist link at all (scanned, synced) never appear in intentBySong, so they
        // keep the Explicit default untouched — which is what makes this recomputation safe to re-run.
        var changed = false;
        foreach (var song in songs)
        {
            if (!intentBySong.TryGetValue(song.Id, out var intent)) continue;
            if (song.AcquisitionIntent == intent) continue;
            song.AcquisitionIntent = intent;
            changed = true;
        }

        if (changed)
            await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Reverts items stuck in <see cref="WishlistItemStatus.Downloading"/> back to Pending. Items are
    /// only transiently Downloading during an active batch, so any found between runs are leftovers
    /// from a crash/restart mid-fetch — reclaim them so they retry. Returns how many were reset.
    /// </summary>
    public async Task<int> ResetStaleDownloadingAsync(MusicHoarderDbContext db, Guid ownerId, CancellationToken ct)
    {
        var stale = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.OwnerUserId == ownerId && w.Status == WishlistItemStatus.Downloading)
            .ToListAsync(ct);

        if (stale.Count == 0) return 0;

        var now = DateTime.UtcNow;
        foreach (var item in stale)
        {
            item.Status = WishlistItemStatus.Pending;
            item.UpdatedAtUtc = now;
        }
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Reset {Count} stale Downloading wishlist items to Pending", stale.Count);
        return stale.Count;
    }

    /// <summary>
    /// Resolves the ordered, enabled download provider chain. When <see cref="IProviderRegistry"/> is
    /// present, runtime toggles and admin-reordered fallback priority are authoritative (and an empty
    /// chain stays empty so disabling all providers pauses downloads rather than falling back to yt-dlp).
    /// </summary>
    public async Task<IReadOnlyList<IDownloadProvider>> ResolveProvidersAsync(CancellationToken ct = default)
    {
        if (providerRegistry is not null)
        {
            return await providerRegistry
                .GetEnabledAsync(ProviderCategory.Download, downloadProviders, p => ProviderModuleIds.ForDownloadProvider(p.Name), ct)
                .ConfigureAwait(false);
        }

        return ResolveProviders();
    }

    public IReadOnlyList<IDownloadProvider> ResolveProviders()
    {
        var resolved = DownloadProviderChain.Resolve(
            DownloadProviderChain.Names(options.CurrentValue), downloadProviders, p => p.Name, logger);
        // An empty/unknown chain still needs something to run: fall back to the first registered
        // provider (historically yt-dlp).
        if (resolved.Count == 0)
            resolved.Add(downloadProviders.First());
        return resolved;
    }

    /// <summary>Normalize to forward slashes to match how the scanner stores <see cref="SongMetadata.SourcePath"/>.</summary>
    private static string NormalizePath(string path) => path.Replace('\\', '/');
}

/// <summary>Files that reached their place, and whether they are the library owner's (whose songs the index makes).</summary>
public sealed record PublishedDownloads(bool ForLibraryOwner, IReadOnlyList<string> Paths);
