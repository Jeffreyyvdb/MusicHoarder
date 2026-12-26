using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Wishlist;

/// <summary>
/// Keeps the wishlist current with its sources (Spotify, Deezer and YouTube) on two cadences from a single loop. Every tick runs a cheap
/// near-real-time <em>fast poll</em> of auto-synced Liked-Songs sources (first page(s) only, newest-first),
/// so a freshly liked song lands on the wishlist within <c>LikedSongsFastPollSeconds</c> instead of waiting
/// the full interval; once per <c>WishlistSyncIntervalMinutes</c> the tick instead runs a <em>full sweep</em>
/// of every auto-synced source (playlists included, paged to completion) to reconcile playlist edits and any
/// older likes the shallow window missed. New tracks are appended as Pending items; when any were added and
/// auto-download is enabled it kicks the download worker directly so it doesn't wait out its idle poll.
/// Mirrors the structure of <see cref="SpotifyLibraryMatchBackgroundService"/>.
/// <para>
/// A full sweep also syncs the public sources (Deezer, YouTube, archived Spotify playlists) of every
/// other account whose requests are fetched (<see cref="DownloadOwners"/>), and every source an
/// owner's request quota cut short (<see cref="WishlistSource.CutShortByQuota"/>), auto-synced or not.
/// </para>
/// </summary>
public class WishlistSyncBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOwnerLookupService ownerLookup,
    JobManager jobManager,
    IOptions<SpotifyOptions> spotifyOptions,
    IOptions<MusicEnricherOptions> enricherOptions,
    Settings.IRuntimeSettingsService runtimeSettings,
    ILogger<WishlistSyncBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var intervalMinutes = Math.Max(0, spotifyOptions.Value.WishlistSyncIntervalMinutes);
        if (intervalMinutes == 0)
        {
            logger.LogInformation("Wishlist sync is disabled (Spotify:WishlistSyncIntervalMinutes = 0)");
            return;
        }

        var fullSweepPeriod = TimeSpan.FromMinutes(intervalMinutes);
        var fastPollSeconds = Math.Max(0, spotifyOptions.Value.LikedSongsFastPollSeconds);
        // Tick at the fast-poll cadence when enabled; otherwise the loop just does full sweeps.
        var tickPeriod = fastPollSeconds > 0 ? TimeSpan.FromSeconds(fastPollSeconds) : fullSweepPeriod;

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(45), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var lastFullSweepUtc = DateTime.MinValue; // first tick runs a full sweep

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;
                var doFull = fastPollSeconds == 0
                    || lastFullSweepUtc == DateTime.MinValue
                    || now - lastFullSweepUtc >= fullSweepPeriod;

                await SyncOnceAsync(full: doFull, stoppingToken);
                if (doFull) lastFullSweepUtc = now;
            }
            // An HTTP timeout is also an OperationCanceledException; only a shutdown ends the loop.
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (SpotifyNotConnectedException)
            {
                // disconnected during run
            }
            catch (SpotifyRateLimitException ex)
            {
                logger.LogWarning(ex, "Spotify rate limited during wishlist sync; will retry on next tick");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Wishlist sync failed");
            }

            try
            {
                await Task.Delay(tickPeriod, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal const int MaxConcurrentSources = 3;

    private sealed record SyncWorkItem(Guid OwnerId, int SourceId, string Name);

    /// <summary>
    /// Runs one sync sweep and returns how many new items were added, kicking the download worker as soon
    /// as the first chunk of library-owner items persists. A full sweep pages every auto-synced source to
    /// completion; a fast poll touches only Liked-Songs sources and stops after
    /// <see cref="SpotifyOptions.WishlistFastPollMaxPages"/> newest-first pages. Independent sources run
    /// with bounded concurrency in isolated scopes. Internal so a single sweep can be unit-tested without
    /// the polling loop.
    /// </summary>
    internal async Task<int> SyncOnceAsync(bool full, CancellationToken ct)
    {
        var ownerId = ownerLookup.OwnerUserId;
        var workItems = new List<SyncWorkItem>();

        using (var discoveryScope = scopeFactory.CreateScope())
        {
            var db = discoveryScope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            workItems.AddRange(await CollectOwnerSourcesAsync(db, ownerId, full, ct));

            // The fast poll is Liked Songs only, which nobody but the library owner has. Items added for
            // another account wait for the download worker's own poll: the kick below starts a job, which
            // clears a paused Download step, and that step is the library owner's to pause.
            if (full)
            {
                var owners = await DownloadOwners.EligibleAsync(db, enricherOptions.Value.StorageMode, ct);
                foreach (var other in owners.Where(id => id != ownerId))
                    workItems.AddRange(await CollectOwnerSourcesAsync(db, other, full, ct));
            }
        }

        if (workItems.Count == 0)
            return 0;

        int? maxPages = full ? null : Math.Max(1, spotifyOptions.Value.WishlistFastPollMaxPages);
        var added = 0;
        var downloadKicked = 0;
        SpotifyRateLimitException? rateLimited = null;
        using var rateLimitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        async Task MaybeKickDownloadOnceAsync(int batchAdded, CancellationToken kickCt)
        {
            if (batchAdded <= 0 || Interlocked.Exchange(ref downloadKicked, 1) != 0)
                return;
            await MaybeKickDownloadAsync(batchAdded, kickCt);
        }

        try
        {
            await Parallel.ForEachAsync(
                workItems,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = MaxConcurrentSources,
                    CancellationToken = rateLimitCts.Token,
                },
                async (item, itemCt) =>
                {
                    try
                    {
                        using var taskScope = scopeFactory.CreateScope();
                        var db = taskScope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
                        var wishlist = taskScope.ServiceProvider.GetRequiredService<IWishlistService>();
                        var source = await db.WishlistSources
                            .IgnoreQueryFilters()
                            .FirstOrDefaultAsync(s => s.Id == item.SourceId, itemCt);
                        if (source is null)
                            return;

                        var isLibraryOwner = LibraryOwner.Owns(item.OwnerId);
                        Func<int, CancellationToken, Task>? onBatchPersisted = isLibraryOwner
                            ? (batchAdded, batchCt) => MaybeKickDownloadOnceAsync(batchAdded, batchCt)
                            : null;

                        WishlistSyncResult result;
                        try
                        {
                            result = await wishlist.SyncSourceAsync(item.OwnerId, source, itemCt, maxPages, onBatchPersisted);
                        }
                        // How a wait too long to sit out surfaces for the owner's own login.
                        catch (HttpRequestException ex)
                            when (source.NeedsSpotify && ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                        {
                            throw new SpotifyRateLimitException(ex.Message);
                        }
                        Interlocked.Add(ref added, result.Added);
                        if (isLibraryOwner && result.Added > 0)
                            await MaybeKickDownloadOnceAsync(result.Added, itemCt);
                    }
                    catch (SpotifyRateLimitException ex)
                    {
                        Interlocked.CompareExchange(ref rateLimited, ex, null);
                        await rateLimitCts.CancelAsync();
                    }
                    catch (OperationCanceledException) when (rateLimitCts.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        // Sibling source hit SpotifyRateLimitException; stop the sweep and retry next tick.
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !itemCt.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "Wishlist sync failed for source {SourceId} ({Name})", item.SourceId, LogSanitizer.ForLog(item.Name));
                    }
                });
        }
        catch (OperationCanceledException) when (rateLimited is not null)
        {
            // Expected when rateLimitCts was canceled by a sibling task hitting SpotifyRateLimitException.
        }

        if (rateLimited is not null)
            throw rateLimited;

        return added;
    }

    private static async Task<List<SyncWorkItem>> CollectOwnerSourcesAsync(
        MusicHoarderDbContext db, Guid ownerId, bool full, CancellationToken ct)
    {
        // IgnoreQueryFilters: this runs in a hosted-service scope where ICurrentUserAccessor has no HTTP
        // user, so the multi-tenant filter would resolve to OwnerUserId == Guid.Empty and hide the owner's
        // rows — silently disabling auto-sync.
        var sourcesQuery = db.WishlistSources
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.OwnerUserId == ownerId && (s.AutoSync || s.CutShortByQuota)
                && s.SourceType != WishlistSourceType.ImportedList);
        if (!full)
            sourcesQuery = sourcesQuery.Where(s => s.SourceType == WishlistSourceType.LikedSongs);

        var sources = await sourcesQuery
            .Select(s => new { s.Id, s.Name, s.SourceType })
            .ToListAsync(ct);
        if (sources.Count == 0)
            return [];

        // Spotify-backed sources (Liked Songs, Spotify playlists) are read through the library owner's
        // Spotify account, so only their own sync, and only while that account is connected; Deezer and
        // YouTube playlists and archived Spotify playlists are read from public listings regardless.
        // Gate only the Spotify-dependent sources so a Deezer- or YouTube-only user's subscriptions
        // still resync when Spotify isn't connected.
        var spotify = LibraryOwner.Owns(ownerId)
            && await db.SpotifySettings
                .IgnoreQueryFilters()
                .AsNoTracking()
                .AnyAsync(s => s.OwnerUserId == ownerId
                    && !string.IsNullOrEmpty(s.AccessToken) && !string.IsNullOrEmpty(s.RefreshToken), ct);
        if (!spotify)
            sources = sources.Where(s => s.SourceType is not (WishlistSourceType.LikedSongs or WishlistSourceType.Playlist)).ToList();

        return sources.Select(s => new SyncWorkItem(ownerId, s.Id, s.Name)).ToList();
    }

    /// <summary>
    /// Wake the download worker immediately when a sync added items, instead of letting it wait out its
    /// idle poll. Gated by the feature switch (deploy-time config) and the auto-download runtime setting —
    /// mirroring the worker's own auto-sweep gate — so it never fires (and logs/SignalCompletes a no-op)
    /// when the feature or auto-download is off.
    /// </summary>
    private async Task MaybeKickDownloadAsync(int added, CancellationToken ct)
    {
        if (!enricherOptions.Value.EnableWishlistDownloads) return;
        if (!(await runtimeSettings.GetAsync(ct)).AutoDownloadWishlist) return;

        if (jobManager.TryStartJobUnlessPaused(JobType.Download, out var jobId))
            logger.LogInformation("Wishlist sync added {Added} item(s); kicked download {JobId}", added, jobId);
    }
}
