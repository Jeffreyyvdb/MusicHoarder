using MusicHoarder.Api.Providers;
using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Download.Cookies;
using MusicHoarder.Api.Import;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Metadata;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Endpoints;

public static class WishlistEndpoints
{
    private static readonly ConcurrentDictionary<int, byte> InFlightSnapshots = new();
    private static readonly SemaphoreSlim SnapshotConcurrency = new(4, 4);

    private static CancellationToken TryGetStoppingToken(IServiceProvider services)
    {
        try
        {
            return services.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None;
        }
        catch (InvalidOperationException)
        {
            return CancellationToken.None;
        }
    }
    public static IEndpointRouteBuilder MapWishlistEndpoints(this IEndpointRouteBuilder app)
    {
        // Every route here but the two the instance's operator runs (album completion, the download
        // trigger) works on the caller's own rows through the per-user query filter, so an account
        // that may download uses them for its own wishlist. The two reads marked AllowDemoRead show
        // the demo account its own (empty) one.
        var group = app.MapGroup("/api/wishlist").WithTags("Wishlist");

        group.MapGet("/", async (
                string? status,
                string? source,
                int? offset,
                int? limit,
                MusicHoarderDbContext db,
                ICurrentUserAccessor currentUser,
                CancellationToken ct) =>
            {
                WishlistItemStatus? statusFilter = null;
                if (!string.IsNullOrWhiteSpace(status))
                {
                    if (!Enum.TryParse(status, ignoreCase: true, out WishlistItemStatus parsed))
                        return Results.BadRequest(new { message = $"Invalid status '{status}'." });
                    statusFilter = parsed;
                }

                var take = Math.Clamp(limit ?? 50, 1, 200);
                var skip = Math.Max(offset ?? 0, 0);

                var query = db.WishlistItems.AsNoTracking().AsQueryable();

                // Album-completion items are a background drip and can outnumber real wishlist rows by
                // orders of magnitude. Since this endpoint pages server-side, they'd consume every page
                // before a user-requested item appeared — so they are excluded unless asked for.
                query = source?.Trim().ToLowerInvariant() switch
                {
                    "albumfill" or "albumcompletion" => query.Where(w => w.Origin == WishlistItemOrigin.AlbumCompletion),
                    "all" => query,
                    // Artist releases are things a person asked for (or followed), so they list with the rest.
                    _ => query.Where(w => w.Origin != WishlistItemOrigin.AlbumCompletion),
                };

                var hasOutstanding = !LibraryOwner.Owns(currentUser.UserId)
                    && await query.AnyAsync(WishlistDownloadProcessor.IsOutstanding, ct);
                var failedCount = statusFilter is null
                    ? await query.CountAsync(
                        w => w.Status == WishlistItemStatus.Failed || w.Status == WishlistItemStatus.NotFound,
                        ct)
                    : 0;
                if (statusFilter is { } s)
                    query = query.Where(w => w.Status == s);

                var total = await query.CountAsync(ct);
                var rawItems = await query
                    // Origin first, mirroring the downloader's claim order — and because album-fill rows
                    // carry a null SpotifyAddedAtUtc, which Postgres sorts NULLS FIRST on DESC and would
                    // otherwise float them to the top of the list.
                    .OrderBy(WishlistItemOrigins.ClaimOrder)
                    // An artist release has no Spotify save date; it sorts by when it was queued.
                    .ThenByDescending(w => w.SpotifyAddedAtUtc ?? w.CreatedAtUtc)
                    .ThenByDescending(w => w.Id)
                    .Skip(skip)
                    .Take(take)
                    .Select(w => new
                    {
                        w.Id,
                        w.SpotifyTrackId,
                        w.DeezerTrackId,
                        w.Title,
                        w.Artist,
                        w.Album,
                        w.Isrc,
                        w.DurationMs,
                        w.AlbumArt,
                        w.SpotifyAddedAtUtc,
                        Status = w.Status.ToString(),
                        w.DownloadProvider,
                        w.DownloadedFilePath,
                        w.DownloadedSongId,
                        w.AttemptCount,
                        w.LastError,
                        w.NextAttemptAtUtc,
                        w.FallbackFromProvider,
                        LibraryEnrichmentStatus = w.DownloadedSong != null ? w.DownloadedSong.EnrichmentStatus.ToString() : null,
                        LibraryBuildStatus = w.DownloadedSong != null ? w.DownloadedSong.LibraryBuildStatus.ToString() : null,
                        w.CreatedAtUtc,
                        w.UpdatedAtUtc,
                        Origin = w.Origin.ToString(),
                        w.ProviderAttemptsJson,
                    })
                    .ToListAsync(ct);

                var items = rawItems.ConvertAll(w =>
                {
                    var attempts = WishlistItem.ParseProviderAttempts(w.ProviderAttemptsJson);
                    return new WishlistItemDto(
                        w.Id,
                        w.SpotifyTrackId,
                        w.DeezerTrackId,
                        w.Title,
                        w.Artist,
                        w.Album,
                        w.Isrc,
                        w.DurationMs,
                        w.AlbumArt,
                        w.SpotifyAddedAtUtc,
                        w.Status,
                        w.DownloadProvider,
                        w.DownloadedFilePath,
                        w.DownloadedSongId,
                        w.AttemptCount,
                        w.LastError,
                        w.NextAttemptAtUtc,
                        w.FallbackFromProvider,
                        w.LibraryEnrichmentStatus,
                        w.LibraryBuildStatus,
                        w.CreatedAtUtc,
                        w.UpdatedAtUtc,
                        w.Origin,
                        attempts.Count > 0 ? attempts : null);
                });

                if (!HostDetails.VisibleTo(currentUser.User))
                    items = items.ConvertAll(item => item.WithoutHostDetails());

                return Results.Ok(new WishlistItemsResponse(total, skip, take, items, hasOutstanding, failedCount));
            })
            .WithName("GetWishlist")
            .WithSummary("Paginated wishlist items, optionally filtered by status. `source` selects user-requested items (default), `albumfill`, or `all`.")
            .RequireCapability(Capability.DownloadMusic)
            .AllowDemoRead();

        group.MapGet("/sources", async (MusicHoarderDbContext db, CancellationToken ct) =>
            {
                var sources = await db.WishlistSources
                    .AsNoTracking()
                    .OrderBy(s => s.SourceType)
                    .ThenBy(s => s.Name)
                    .Select(s => new WishlistSourceDto(
                        s.Id,
                        s.SourceType.ToString(),
                        s.SourceType == WishlistSourceType.DeezerPlaylist ? "deezer"
                            : s.SourceType == WishlistSourceType.YouTubePlaylist ? "youtube"
                            : s.SourceType == WishlistSourceType.ImportedList ? "import"
                            : "spotify",
                        s.SpotifyPlaylistId,
                        s.DeezerPlaylistId,
                        s.YouTubePlaylistId,
                        s.Name,
                        s.ImageUrl,
                        s.AutoSync,
                        s.LastSyncedAtUtc,
                        s.CreatedAtUtc,
                        db.WishlistItems.Count(w => w.WishlistSourceId == s.Id)))
                    .ToListAsync(ct);

                return Results.Ok(new { sources });
            })
            .WithName("GetWishlistSources")
            .WithSummary("Lists the owner's wishlist sources.")
            .RequireCapability(Capability.DownloadMusic)
            .AllowDemoRead();

        group.MapPost("/sources", async (
                AddWishlistSourceRequest body,
                IWishlistService wishlist,
                IServiceScopeFactory scopeFactory,
                ICurrentUserAccessor currentUser,
                MusicHoarderDbContext db,
                IOptions<MusicEnricherOptions> options,
                ILoggerFactory loggerFactory,
                HttpContext http,
                CancellationToken ct) =>
            {
                // Accept both the Spotify shape ({ type, playlistId }, archived Spotify playlists too) and
                // the Deezer discover shape ({ sourceType, deezerPlaylistId }); the front-ends differ by
                // provider. A YouTube playlist carries { sourceType, youTubePlaylistId }.
                var typeStr = body.SourceType ?? body.Type;
                if (!Enum.TryParse(typeStr, ignoreCase: true, out WishlistSourceType type) || !Enum.IsDefined(type))
                    return Results.BadRequest(new { message = "type must be 'LikedSongs', 'Playlist', 'SpotifyArchivePlaylist', 'DeezerPlaylist' or 'YouTubePlaylist'." });

                var playlistId = type switch
                {
                    WishlistSourceType.DeezerPlaylist => body.DeezerPlaylistId,
                    WishlistSourceType.YouTubePlaylist => body.YouTubePlaylistId,
                    _ => body.PlaylistId,
                };

                var ownerId = currentUser.UserId;
                if (!LibraryOwner.Owns(ownerId) && MemberRequests.ReadsTheLibraryOwnersSpotify(type))
                    return MemberRequests.SpotifySourceRefusal();
                if (!LibraryOwner.Owns(ownerId) && type == WishlistSourceType.YouTubePlaylist
                    && !MemberRequests.MayReadYouTubeList(playlistId?.Trim()))
                    return MemberRequests.YouTubeListRefusal();

                // The snapshot adds only what the caller's quota has room for, and later syncs the rest
                // as room frees up; with no room at all there is nothing to start.
                var room = await MemberQuotas.RequestsAsync(db, options.Value, QuotaHolder.Of(currentUser), ct);
                if (room.IsFull)
                    return MemberQuotas.RequestRefusal(room);

                try
                {
                    // Create the source row synchronously (fast), then snapshot its tracks off the
                    // request path: a large library is dozens of sequential provider calls and would
                    // blow past the gateway timeout (504). The snapshot persists per page, so items
                    // appear on the wishlist progressively; auto-synced sources also self-heal on the
                    // periodic WishlistSyncBackgroundService tick if this run is interrupted.
                    var source = await wishlist.CreateOrUpdateSourceAsync(ownerId, type, playlistId, body.AutoSync ?? false, ct);

                    var sourceId = source.Id;
                    var stopping = TryGetStoppingToken(http.RequestServices);
                    // Deduplicate concurrent snapshots for the same source and bound parallel snapshot
                    // work so repeated POSTs cannot fan out unbounded background scrapes.
                    if (InFlightSnapshots.TryAdd(sourceId, 0))
                    {
                        _ = Task.Run(async () =>
                        {
                            var acquired = false;
                            try
                            {
                                await SnapshotConcurrency.WaitAsync(stopping);
                                acquired = true;
                                using var scope = scopeFactory.CreateScope();
                                var logger = loggerFactory.CreateLogger("WishlistSourceSnapshot");
                                var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
                                var svc = scope.ServiceProvider.GetRequiredService<IWishlistService>();
                                var src = await db.WishlistSources
                                    .IgnoreQueryFilters()
                                    .FirstOrDefaultAsync(s => s.Id == sourceId, stopping);
                                if (src is not null)
                                {
                                    var jobManager = scope.ServiceProvider.GetRequiredService<JobManager>();
                                    var kicked = 0;

                                    async Task KickDownloadsOnceAsync(CancellationToken kickCt)
                                    {
                                        if (Interlocked.Exchange(ref kicked, 1) != 0)
                                            return;

                                        // Wake the download worker now rather than waiting its idle poll, so a
                                        // just-added source's tracks start fetching immediately. Gated by the
                                        // feature switch (config) + the auto-download runtime setting (mirrors the
                                        // worker's own auto-sweep gate). Anyone but the library owner only wakes
                                        // the worker, which applies those gates itself.
                                        if (!LibraryOwner.Owns(ownerId))
                                        {
                                            jobManager.WakeDownloads();
                                            return;
                                        }

                                        var opts = scope.ServiceProvider.GetRequiredService<IOptions<MusicEnricherOptions>>().Value;
                                        var runtime = scope.ServiceProvider.GetRequiredService<Settings.IRuntimeSettingsService>();
                                        var autoDownload = (await runtime.GetAsync(kickCt)).AutoDownloadWishlist;
                                        if (opts.EnableWishlistDownloads && autoDownload)
                                            jobManager.TryStartJob(JobType.Download, out _, out _);
                                    }

                                    var result = await svc.SyncSourceAsync(
                                        ownerId,
                                        src,
                                        stopping,
                                        onBatchPersisted: (batchAdded, batchCt) =>
                                            batchAdded > 0 ? KickDownloadsOnceAsync(batchCt) : Task.CompletedTask);

                                    if (result.Added > 0)
                                        await KickDownloadsOnceAsync(stopping);
                                }
                            }
                            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                            {
                            }
                            catch (Exception ex)
                            {
                                var logger = loggerFactory.CreateLogger("WishlistSourceSnapshot");
                                logger.LogWarning(ex, "Background wishlist snapshot failed for source {SourceId} (auto-sync will retry)", sourceId);
                            }
                            finally
                            {
                                if (acquired)
                                    SnapshotConcurrency.Release();
                                InFlightSnapshots.TryRemove(sourceId, out _);
                            }
                        }, CancellationToken.None);
                    }

                    return Results.Json(new { sourceId, queued = true }, statusCode: StatusCodes.Status202Accepted);
                }
                catch (SourceQuotaExceededException ex)
                {
                    return MemberQuotas.SourceRefusal(ex.Room);
                }
                catch (InvalidOperationException ex)
                {
                    return Results.BadRequest(new { message = ex.Message });
                }
            })
            .WithName("AddWishlistSource")
            .WithSummary("Add Liked Songs, a Spotify playlist, a Deezer discover playlist or a YouTube playlist as a wishlist source; tracks snapshot in the background.")
            .RequireMusicRequest()
            .AddEndpointFilter<SpotifyExceptionFilter>();

        group.MapPatch("/sources/{id:int}", async (
                int id,
                PatchWishlistSourceRequest body,
                MusicHoarderDbContext db,
                CancellationToken ct) =>
            {
                var source = await db.WishlistSources.FirstOrDefaultAsync(s => s.Id == id, ct);
                if (source is null)
                    return Results.NotFound(new { message = $"Wishlist source {id} not found." });

                if (body.AutoSync == true && source.SourceType == WishlistSourceType.ImportedList)
                    return Results.BadRequest(new { message = "An imported list has nothing to sync." });
                if (body.AutoSync is { } autoSync)
                    source.AutoSync = autoSync;
                await db.SaveChangesAsync(ct);
                return Results.Ok(new { source.Id, source.AutoSync });
            })
            .WithName("UpdateWishlistSource")
            .WithSummary("Toggle a wishlist source's auto-sync.")
            .RequireMusicRequest();

        group.MapDelete("/sources/{id:int}", async (
                int id,
                MusicHoarderDbContext db,
                Playlists.ILibraryPlaylistExporter playlistExporter,
                CancellationToken ct) =>
            {
                var source = await db.WishlistSources.FirstOrDefaultAsync(s => s.Id == id, ct);
                if (source is null)
                    return Results.NotFound(new { message = $"Wishlist source {id} not found." });

                // Its playlist goes too, unless songs were added to it here (see PlaylistSources).
                var playlistFile = await Playlists.PlaylistSources.DetachAsync(db, source, ct);

                // Items survive (their FK nulls out via OnDelete.SetNull) so already-acquired tracks remain.
                db.WishlistSources.Remove(source);
                await db.SaveChangesAsync(ct);
                await playlistExporter.RemoveFileAsync(playlistFile, ct);
                return Results.Ok(new { message = "Source removed." });
            })
            .WithName("DeleteWishlistSource")
            .WithSummary("Remove a wishlist source (keeps already-acquired items).")
            .RequireMusicRequest();

        group.MapGet("/items/{id:int}/candidates", GetItemCandidates)
            .WithName("GetWishlistItemCandidates")
            .WithSummary("Search selectable download candidates for a wishlist item (capped to YtDlpSearch.ResultCount with a 15-second timeout).")
            .RequireCapability(Capability.DownloadMusic);

        group.MapPost("/items/{id:int}/retry", RetryItemEndpoint)
            .WithName("RetryWishlistItem")
            .WithSummary("Reset a wishlist item to Pending so the download worker retries it, optionally with a sourceUrl or provider override.")
            .RequireMusicRequest();

        group.MapPost("/items/retry-failed", RetryFailed)
            .WithName("RetryFailedWishlistItems")
            .WithSummary("Reset all Failed/NotFound items to Pending so the next download sweep retries them.")
            .RequireMusicRequest();

        group.MapDelete("/items/{id:int}", async (
                int id, MusicHoarderDbContext db, ICurrentUserAccessor currentUser, CancellationToken ct) =>
            {
                var ownerId = currentUser.UserId;
                using var claim = await WishlistDownloadProcessor.LockMemberClaimsAsync(ownerId, ct);
                var item = await db.WishlistItems.FirstOrDefaultAsync(w => w.Id == id, ct);
                if (item is null)
                    return Results.NotFound(new { message = $"Wishlist item {id} not found." });

                if (!LibraryOwner.Owns(ownerId) && item.Status == WishlistItemStatus.Downloading)
                    return DownloadInProgress("Wait for the download to finish before removing this request.");

                db.WishlistItems.Remove(item);
                await db.SaveChangesAsync(ct);
                return Results.Ok(new { message = "Item removed." });
            })
            .WithName("DeleteWishlistItem")
            .WithSummary("Remove a wishlist item.")
            .RequireMusicRequest();

        group.MapPost("/complete-albums", async (
                AlbumCompletionSweep sweep,
                CancellationToken ct) =>
            {
                // Run inline rather than nudging the background loop. The sweep does no network I/O —
                // it reads owned songs plus reconciled tracklists and writes wishlist rows — and is
                // capped per pass, so it answers immediately. That matters more than it sounds: the
                // background loop ticks hourly, so without this, turning the feature on looks broken
                // for up to an hour. Returning the outcome also lets the UI explain a zero result,
                // which is a perfectly normal one (every album complete, or all of them compilations).
                var result = await sweep.SweepAsync(ct);
                return Results.Ok(new
                {
                    albumsExamined = result.AlbumsExamined,
                    tracksQueued = result.TracksQueued,
                    albumsFilled = result.AlbumsFilled,
                    albumsSkipped = result.AlbumsSkipped,
                    albumsAlreadyComplete = result.AlbumsAlreadyComplete,
                    idleReason = result.IdleReason,
                });
            })
            .WithName("RunAlbumCompletion")
            .WithSummary("Run one album-completion pass now and report what it queued, skipped, or why it did nothing.")
            .RequireAdmin();

        group.MapPost("/download", async (JobManager jobManager, IOptions<MusicEnricherOptions> options,
                IProviderRegistry registry, CancellationToken ct) =>
            {
                var opts = options.Value;
                if (!opts.EnableWishlistDownloads)
                    return Results.Conflict(new { message = "Wishlist downloads are turned off in server configuration." });
                if (string.IsNullOrWhiteSpace(opts.DownloadDirectory))
                    return Results.Conflict(new { message = "No download directory is configured (MusicEnricher:DownloadDirectory)." });

                if (!await registry.HasAnyEnabledAsync(ProviderCategory.Download, ct))
                    return Results.Conflict(new { message = "All wishlist download providers are disabled." });

                if (!jobManager.TryStartJob(JobType.Download, out var jobId, out _))
                    return Results.Conflict(new { message = "A download job is already running." });

                return Results.Accepted("/api/enrichment/status", new { jobId });
            })
            .WithName("TriggerWishlistDownload")
            .WithSummary("Kick off a download sweep of Pending wishlist items.")
            .RequireAdmin();

        return app;
    }

    internal static readonly TimeSpan CandidateSearchTimeout = TimeSpan.FromSeconds(15);

    internal static async Task<IResult> GetItemCandidates(
        int id,
        string? q,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        IYtDlpCookieJar cookieJar,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct)
    {
        var item = await db.WishlistItems.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id, ct);
        if (item is null)
            return Results.NotFound(new { message = $"Wishlist item {id} not found." });

        var opts = options.Value;
        var forLibraryOwner = LibraryOwner.Owns(currentUser.UserId);
        var req = new DownloadRequest(
            item.Artist, item.Title, item.Album, item.Isrc, item.DurationMs,
            opts.DownloadDirectory ?? string.Empty,
            item.SpotifyTrackId, item.SourceUrl, IsLibraryOwner: forLibraryOwner);

        var queryText = !string.IsNullOrWhiteSpace(q)
            ? q.Trim()
            : string.IsNullOrWhiteSpace(item.Artist)
                ? item.Title.Trim()
                : $"{item.Artist} {item.Title}".Trim();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(CandidateSearchTimeout);

        await using var cookies = forLibraryOwner ? await cookieJar.AcquireAsync(timeoutCts.Token) : null;
        try
        {
            var outcome = await YtDlpSearch.RunAsync(
                opts,
                req,
                cookies?.Path,
                timeoutCts.Token,
                anonymous: !forLibraryOwner,
                queryOverride: string.IsNullOrWhiteSpace(q) ? null : q.Trim());

            var candidates = outcome.Candidates
                .Take(YtDlpSearch.ResultCount)
                .Select(c => new WishlistCandidateDto(
                    c.Id,
                    c.Title,
                    c.Channel,
                    c.DurationSeconds is { } d && d > 0 ? (int)Math.Round(d) : null,
                    c.ThumbnailUrl,
                    ImportUrlParser.YouTubeWatchUrl(c.Id),
                    CleanEditLabel.IsUnrequestedCleanEdit(c.Title, item.Artist, item.Title)))
                .ToList();

            string? error = null;
            if (candidates.Count == 0 && outcome.Status == YtDlpSearchStatus.Failed)
            {
                error = HostDetails.VisibleTo(currentUser.User)
                    ? YtDlpErrors.Describe(outcome.ExitCode, outcome.Stderr)
                    : MemberRequests.CategorizeError(outcome.Stderr, nameof(WishlistItemStatus.Failed));
            }

            return Results.Ok(new WishlistCandidatesResponse(queryText, candidates, error));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Results.Json(
                new { message = "Candidate search timed out after 15 seconds. Try a more specific search query." },
                statusCode: StatusCodes.Status504GatewayTimeout);
        }
    }

    private static async Task<IResult> RetryItemEndpoint(
        int id,
        HttpRequest request,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        JobManager jobManager,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct)
    {
        RetryWishlistItemRequest? body = null;
        if (request.HasJsonContentType() && request.ContentLength != 0)
        {
            try
            {
                body = await request.ReadFromJsonAsync<RetryWishlistItemRequest>(ct);
            }
            catch (System.Text.Json.JsonException)
            {
                return Results.BadRequest(new { message = "Invalid JSON request body." });
            }
        }

        return await RetryItem(id, body, db, currentUser, jobManager, options, ct);
    }

    internal static Task<IResult> RetryItem(
        int id,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        JobManager jobManager,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct) =>
        RetryItem(id, null, db, currentUser, jobManager, options, ct);

    internal static async Task<IResult> RetryItem(
        int id,
        RetryWishlistItemRequest? body,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        JobManager jobManager,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct)
    {
        var item = await db.WishlistItems.FirstOrDefaultAsync(w => w.Id == id, ct);
        if (item is null)
            return Results.NotFound(new { message = $"Wishlist item {id} not found." });

        string? validatedSourceUrl = null;
        string? validatedYouTubeId = null;
        if (!string.IsNullOrWhiteSpace(body?.SourceUrl))
        {
            var rawUrl = body.SourceUrl.Trim();
            if (!ImportUrlParser.TryParse(rawUrl, out var kind, out var videoId) || kind != ImportUrlKind.YouTube)
                return Results.BadRequest(new { message = "sourceUrl must be a valid YouTube video URL." });
            validatedSourceUrl = ImportUrlParser.YouTubeWatchUrl(videoId);
            validatedYouTubeId = videoId;
        }

        string? validatedProvider = null;
        if (!string.IsNullOrWhiteSpace(body?.Provider))
        {
            validatedProvider = body.Provider.Trim();
            if (validatedProvider.Length > 64)
                return Results.BadRequest(new { message = "provider name is too long." });
        }

        // Another account's download runs outside the claim lock, and its row must stay Downloading
        // until it is done: a requeue would let the request be removed while it runs. Under the lock
        // the worker cannot claim the row between the check and the save.
        using var claim = await WishlistDownloadProcessor.LockMemberClaimsAsync(currentUser.UserId, ct);
        var holder = QuotaHolder.Of(currentUser);
        using var admission = await MemberQuotas.AdmitRequestsAsync(db, options.Value, holder, ct);
        // The worker may have claimed or finished the download since the read, or another request may
        // have deleted it.
        if (claim is not null || admission.Room.Limit is not null)
        {
            await db.Entry(item).ReloadAsync(ct);
            if (db.Entry(item).State == EntityState.Detached)
                return Results.NotFound(new { message = $"Wishlist item {id} not found." });
        }
        if (claim is not null && item.Status == WishlistItemStatus.Downloading)
            return DownloadInProgress("This request is downloading now.");
        if (MemberQuotas.RequeueAdds(item) && admission.Room.IsFull)
        {
            var room = await MemberQuotas.RequestsAsync(db, options.Value, holder, ct, excludingItemId: item.Id);
            if (room.IsFull)
                return MemberQuotas.RequestRefusal(room);
        }

        item.Requeue(DateTime.UtcNow);
        if (validatedSourceUrl is not null)
        {
            item.SourceUrl = validatedSourceUrl;
            // One request per video and account (unique index), so another request for it keeps the id.
            if (item.YouTubeVideoId is null
                && !await db.WishlistItems.AnyAsync(w => w.Id != item.Id && w.YouTubeVideoId == validatedYouTubeId, ct))
                item.YouTubeVideoId = validatedYouTubeId;
            // A picked YouTube URL should be fetched via yt-dlp first unless the caller named another provider.
            item.PreferredDownloadProvider = validatedProvider ?? "yt-dlp";
        }
        else if (validatedProvider is not null)
        {
            item.PreferredDownloadProvider = validatedProvider;
        }

        await db.SaveChangesAsync(ct);
        if (validatedSourceUrl is not null || validatedProvider is not null)
            jobManager.WakeDownloads();
        else
            WakeForOthers(jobManager, currentUser, requeued: 1);

        return Results.Ok(new
        {
            item.Id,
            status = item.Status.ToString(),
            sourceUrl = item.SourceUrl,
            provider = item.PreferredDownloadProvider,
        });
    }

    internal const string ItemDownloadingCode = "wishlist_item_downloading";

    private static IResult DownloadInProgress(string detail) => Results.Problem(
        title: "Download in progress",
        detail: detail,
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["errorCode"] = ItemDownloadingCode });

    /// <summary>
    /// A retry by the library owner waits for the next sweep, as it always has. Nobody else can start
    /// one (the trigger is the operator's), so theirs wakes the worker instead of waiting out its poll,
    /// when it gave the worker something to do.
    /// </summary>
    private static void WakeForOthers(JobManager jobManager, ICurrentUserAccessor currentUser, int requeued)
    {
        if (requeued > 0 && !LibraryOwner.Owns(currentUser.UserId))
            jobManager.WakeDownloads();
    }

    internal static async Task<IResult> RetryFailed(
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        JobManager jobManager,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct)
    {
        // Bulk-requeue every Failed/NotFound item to Pending so the next download sweep
        // re-attempts them — used after fixing a systemic cause (e.g. a missing downloader
        // dependency) where retrying thousands of rows one by one is impractical.
        // The library owner's Downloading rows are leftovers this resets as it always has. Anyone
        // else's may be running right now (their download keeps the row Downloading until it is
        // done), and the worker reclaims a stale one between runs anyway.
        var now = DateTime.UtcNow;
        var resetsDownloading = LibraryOwner.Owns(currentUser.UserId);
        var retryable = db.WishlistItems
            .Where(w => w.Status == WishlistItemStatus.Failed
                || w.Status == WishlistItemStatus.NotFound
                || (resetsDownloading && w.Status == WishlistItemStatus.Downloading));
        Task<int> Requeue(IQueryable<WishlistItem> rows) => rows
            .ExecuteUpdateAsync(s => s
                .SetProperty(w => w.Status, WishlistItemStatus.Pending)
                .SetProperty(w => w.LastError, (string?)null)
                .SetProperty(w => w.ProviderAttemptsJson, (string?)null)
                .SetProperty(w => w.PreferredDownloadProvider, (string?)null)
                .SetProperty(w => w.AttemptCount, 0)
                .SetProperty(w => w.NextAttemptAtUtc, (DateTime?)null)
                .SetProperty(w => w.UpdatedAtUtc, now), ct);

        using var admission = await MemberQuotas.AdmitRequestsAsync(db, options.Value, QuotaHolder.Of(currentUser), ct);
        var room = admission.Room;
        if (room.Limit is null)
        {
            var all = await Requeue(retryable);
            WakeForOthers(jobManager, currentUser, all);
            return Results.Ok(new { reset = all });
        }

        // A limited caller gets back only as many parked rows as its quota has room for, in the
        // order the downloader would claim them.
        var parked = await retryable
            .Where(MemberQuotas.IsNotOutstanding)
            .OrderBy(WishlistItemOrigins.ClaimOrder)
            .ThenByDescending(w => w.SpotifyAddedAtUtc)
            .ThenBy(w => w.Id)
            .Select(w => w.Id)
            .ToListAsync(ct);
        var allowed = parked.Take(room.Remaining).ToList();
        var reset = await Requeue(retryable.Where(WishlistDownloadProcessor.IsOutstanding))
            + (allowed.Count > 0 ? await Requeue(db.WishlistItems.Where(w => allowed.Contains(w.Id))) : 0);
        WakeForOthers(jobManager, currentUser, reset);
        return Results.Ok(new { reset, leftOut = parked.Count - allowed.Count });
    }
}

public sealed record WishlistItemDto(
    int Id,
    string? SpotifyTrackId,
    string? DeezerTrackId,
    string Title,
    string Artist,
    string? Album,
    string? Isrc,
    int DurationMs,
    string? AlbumArt,
    DateTime? SpotifyAddedAtUtc,
    string Status,
    string? DownloadProvider,
    string? DownloadedFilePath,
    int? DownloadedSongId,
    int AttemptCount,
    string? LastError,
    DateTime? NextAttemptAtUtc,
    string? FallbackFromProvider,
    string? LibraryEnrichmentStatus,
    string? LibraryBuildStatus,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    string Origin,
    IReadOnlyList<WishlistProviderAttempt>? ProviderAttempts = null)
{
    /// <summary>
    /// The row for a caller who may not see the host (<see cref="HostDetails"/>): no file path, no provider
    /// (a song reused from a stored file has none, which would tell that another library has it), no raw
    /// stderr, and a safe categorized failure reason.
    /// </summary>
    public WishlistItemDto WithoutHostDetails() => this with
    {
        DownloadProvider = null,
        DownloadedFilePath = null,
        FallbackFromProvider = null,
        LastError = LastError is null && (ProviderAttempts is null || ProviderAttempts.Count == 0)
            ? null
            : MemberRequests.CategorizeError(LastError, Status, ProviderAttempts),
        ProviderAttempts = null,
    };
}

public sealed record RetryWishlistItemRequest(
    string? SourceUrl = null,
    string? Provider = null);

public sealed record WishlistCandidateDto(
    string VideoId,
    string Title,
    string Channel,
    int? DurationSeconds,
    string? ThumbnailUrl,
    string Url,
    bool IsCleanEdit = false);

public sealed record WishlistCandidatesResponse(
    string Query,
    IReadOnlyList<WishlistCandidateDto> Candidates,
    string? Error = null);

public sealed record WishlistItemsResponse(
    int Total,
    int Offset,
    int Limit,
    IReadOnlyList<WishlistItemDto> Items,
    bool HasOutstanding = false,
    int FailedCount = 0);

public sealed record WishlistSourceDto(
    int Id,
    string SourceType,
    string Provider,
    string? SpotifyPlaylistId,
    string? DeezerPlaylistId,
    string? YouTubePlaylistId,
    string Name,
    string? ImageUrl,
    bool AutoSync,
    DateTime? LastSyncedAtUtc,
    DateTime CreatedAtUtc,
    int ItemCount);

public sealed record AddWishlistSourceRequest(
    string? Type,
    string? SourceType,
    string? PlaylistId,
    string? DeezerPlaylistId,
    bool? AutoSync,
    string? YouTubePlaylistId = null);

public sealed record PatchWishlistSourceRequest(bool? AutoSync);
