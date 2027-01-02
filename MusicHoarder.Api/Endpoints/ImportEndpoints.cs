using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Catalog;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Discover;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Import;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// Single-track "add from URL": paste a Spotify track or YouTube video link, resolve it to editable
/// metadata, then queue it for download. The download flows through the existing
/// scan → fingerprint → enrich → build pipeline like any wishlist item — and on a Push instance, the
/// built track auto-syncs to the public receiver. For any account that may download: the item is the
/// caller's own, and it is fetched into the caller's own library.
/// </summary>
public static class ImportEndpoints
{
    public static IEndpointRouteBuilder MapImportEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/import").WithTags("Import");

        group.MapPost("/resolve", async (
                ImportResolveRequest body,
                ISpotifyCatalogSearchService catalog,
                IYouTubeMetadataResolver youtube,
                MusicHoarderDbContext db,
                ICurrentUserAccessor currentUser,
                IOptions<SpotifyOptions> spotifyOptions,
                CancellationToken ct) =>
            {
                var hostDetails = HostDetails.VisibleTo(currentUser.User);

                if (!ImportUrlParser.TryParse(body.Url, out var kind, out var id))
                {
                    // A playlist is not one track, but it is something this app can add: say so, with
                    // the provider, so the dialog can offer to keep the playlist in sync instead.
                    if (PlaylistUrlParser.TryParse(body.Url, out var playlistProvider, out var playlistId))
                        return Results.BadRequest(new
                        {
                            error = "playlist_link",
                            message = "That is a playlist link, not a single track.",
                            provider = playlistProvider,
                            playlistId,
                        });

                    return Results.BadRequest(new
                    {
                        error = "invalid_url",
                        message = "Paste a Spotify track link (open.spotify.com/track/…) or a YouTube video link.",
                    });
                }

                if (kind == ImportUrlKind.SpotifyTrack)
                {
                    // The caller's own stored app credentials, else the server's: a catalog lookup by
                    // client credentials, which never touches the library owner's Spotify account.
                    var settings = await db.SpotifySettings.AsNoTracking().FirstOrDefaultAsync(ct);
                    var (clientId, clientSecret) = SpotifyAppCredentialsResolver.Resolve(settings, spotifyOptions.Value);
                    if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
                        return Results.UnprocessableEntity(new
                        {
                            error = "spotify_not_configured",
                            message = hostDetails
                                ? "Spotify API credentials are not configured. Add them in Settings to import Spotify links."
                                : "Spotify links cannot be read on this server. Paste a YouTube link instead.",
                        });

                    var track = await catalog.GetTrackAsync(clientId!, clientSecret!, id, ct);
                    if (track is null)
                        return Results.NotFound(new
                        {
                            error = "not_found",
                            message = "That Spotify track could not be found.",
                        });

                    return Results.Ok(new ImportResolveResponse(
                        Source: "spotify",
                        Title: track.Title,
                        Artist: track.Artist,
                        Album: string.IsNullOrWhiteSpace(track.AlbumName) ? null : track.AlbumName,
                        DurationMs: track.DurationMs,
                        CoverUrl: track.AlbumArtUrl,
                        SpotifyTrackId: track.Id,
                        Isrc: track.Isrc,
                        SourceUrl: null));
                }

                // YouTube: probe the canonical watch URL (tracking/playlist params already stripped).
                var watchUrl = ImportUrlParser.YouTubeWatchUrl(id);
                var probe = await youtube.ProbeAsync(watchUrl, currentUser.UserId, ct);
                if (!probe.Ok)
                {
                    // Lead with the actionable hint (bot check / missing JS runtime / private / …) and
                    // fall back to a generic message; include the raw yt-dlp detail for diagnostics.
                    // The hint and the detail describe the server (its cookies, its yt-dlp), so only a
                    // caller who may see the host gets them.
                    const string generic = "Could not read that YouTube video. It may be private, age-restricted, or yt-dlp is unavailable.";
                    return Results.UnprocessableEntity(new
                    {
                        error = probe.BinaryMissing ? "youtube_unavailable" : "youtube_probe_failed",
                        message = hostDetails ? probe.Hint ?? generic : MemberRequests.UnreadableVideo(probe),
                        detail = hostDetails ? probe.Detail : null,
                    });
                }

                var result = probe.Result!;
                return Results.Ok(new ImportResolveResponse(
                    Source: "youtube",
                    Title: result.Title,
                    Artist: result.Artist,
                    // YouTube Music entries carry a real album; a plain video has none, so the preview
                    // offers the single name the import would file it under (editable by the owner).
                    Album: DownloadTagWriter.ResolveAlbum(result.Album, result.Title),
                    DurationMs: result.DurationMs,
                    CoverUrl: result.ThumbnailUrl,
                    SpotifyTrackId: null,
                    Isrc: null,
                    SourceUrl: watchUrl));
            })
            .WithName("ImportResolve")
            .WithSummary("Resolve a pasted Spotify track / YouTube video URL into editable, download-ready metadata.")
            .RequireMusicRequest();

        group.MapPost("/", ImportTrack)
            .WithName("ImportTrack")
            .WithSummary("Queue a resolved track for download (creates a wishlist item and triggers a download sweep).")
            .RequireMusicRequest();

        group.MapDelete("/{wishlistItemId:int}/like", WithdrawLike)
            .WithName("ImportWithdrawLike")
            .WithSummary("Take back a like that waits for its song. Names the song when it has arrived, whose own like is then the one to remove.")
            .RequireMusicRequest();

        group.MapPost("/upload", UploadAudio)
            .WithName("UploadAudio")
            .WithSummary("Upload a local audio file into managed staging and trigger an immediate scan.")
            .DisableAntiforgery()
            // The scanner files everything it finds under the instance owner, so a member's upload would
            // land in the owner's library instead of their own.
            .RequireAdmin();

        return app;
    }

    internal static async Task<IResult> WithdrawLike(int wishlistItemId, MusicHoarderDbContext db, CancellationToken ct)
    {
        // The save waits for an arrival being settled, so the song read after it is the one that got the like.
        var item = await db.WishlistItems.FirstOrDefaultAsync(w => w.Id == wishlistItemId, ct);
        if (item is null)
            return Results.NotFound(new { error = "not_found", message = "That request is gone." });
        item.LikeOnArrivalAtUtc = null;
        db.Entry(item).Property(w => w.LikeOnArrivalAtUtc).IsModified = true;
        await db.SaveChangesAsync(ct);
        var linked = await db.WishlistItems.Where(w => w.Id == wishlistItemId)
            .Select(w => new { w.OwnerUserId, w.DownloadedSongId }).FirstOrDefaultAsync(ct);
        if (linked?.DownloadedSongId is not { } linkedId)
            return Results.Ok(new { songId = (int?)null });
        // The like went to the song that stands for a duplicate, so that is the one to name.
        var shown = await PlaylistTracks.PlayableForOwnerAsync(db, linked.OwnerUserId, [linkedId], ct);
        return Results.Ok(new { songId = (int?)shown.GetValueOrDefault(linkedId, linkedId) });
    }

    internal static async Task<IResult> ImportTrack(
        ImportTrackRequest body,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        JobManager jobManager,
        IDeezerCatalogService deezer,
        IOptionsMonitor<MusicEnricherOptions> options,
        CancellationToken ct,
        IYouTubeMetadataResolver? youTubeProbe = null,
        ArrivalWishes? wishes = null)
    {
        var opts = options.CurrentValue;
        var showsHostDetails = HostDetails.VisibleTo(currentUser.User);
        if (!opts.EnableWishlistDownloads)
            return Results.Conflict(new
            {
                error = "downloads_disabled",
                message = showsHostDetails
                    ? "Downloads are disabled (MusicEnricher:EnableWishlistDownloads)."
                    : "Downloads are disabled on this server.",
            });
        if (string.IsNullOrWhiteSpace(opts.DownloadDirectory))
            return Results.Conflict(new
            {
                error = "no_download_directory",
                message = showsHostDetails
                    ? "No download directory is configured (MusicEnricher:DownloadDirectory)."
                    : "Downloads are not configured on this server.",
            });

        // The like lands on the song later, so it asks now for the right that liking a song takes.
        if (body.Like && currentUser.User is { } liker && !liker.Can(Capability.TrackListening))
            return Results.Json(
                new { error = "capability_required", capability = nameof(Capability.TrackListening) },
                statusCode: StatusCodes.Status403Forbidden);

        if (body.PlaylistId is { } playlistId)
        {
            var playlist = await db.Playlists.AsNoTracking().Include(p => p.Collaborators).FirstOrDefaultAsync(p => p.Id == playlistId, ct);
            if (playlist is null)
                return Results.NotFound(new { error = "playlist_not_found", message = "That playlist is gone." });
            if (!playlist.TracksEditableBy(currentUser.UserId))
                return PlaylistsEndpoints.EditorOnlyForbidden();
            if (playlist.IsSmart)
                return Results.Conflict(new { error = "smart_playlist", message = "A smart playlist fills itself, so songs cannot be added to it." });
        }
        var hasWishes = body.Like || body.PlaylistId is not null;

        async Task KeepWishesAsync(int itemId)
        {
            if (!hasWishes || wishes is null)
                return;
            await wishes.KeepAsync(itemId, body.Like, body.PlaylistId, ct);
            await wishes.GrantArrivedAsync(ct, currentUser.UserId);
        }

        // A Deezer track fills whatever the body left blank, so a client can send the id alone.
        var deezerTrackId = string.IsNullOrWhiteSpace(body.DeezerTrackId) ? null : body.DeezerTrackId.Trim();
        DeezerCatalogTrack? deezerTrack = null;
        if (deezerTrackId is not null)
        {
            if (!CatalogIds.IsValid(deezerTrackId))
                return Results.BadRequest(new { error = "invalid_deezer_id", message = "A Deezer track id is digits only." });

            try
            {
                deezerTrack = await deezer.LookupByIdAsync(deezerTrackId, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or ProviderRateLimitedException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                return Results.Json(
                    new { error = "catalog_unavailable", message = "Deezer could not be reached. Try again in a moment." },
                    statusCode: StatusCodes.Status502BadGateway);
            }

            if (deezerTrack is null)
                return Results.NotFound(new { error = "not_found", message = "Deezer has no such track." });
        }

        var title = FirstFilled(body.Title, deezerTrack?.Title);
        var artist = FirstFilled(body.Artist, deezerTrack?.Artist);
        if (title.Length == 0)
            return Results.BadRequest(new { error = "title_required", message = "A title is required." });

        // Never queue an albumless item — the downloader stamps this onto the file, and a blank
        // album is what lands the track in an "Unknown Album" destination folder with no cover.
        var album = DownloadTagWriter.ResolveAlbum(FirstFilled(body.Album, deezerTrack?.AlbumName), title);
        var isrc = FirstFilled(body.Isrc, deezerTrack?.Isrc).NullIfBlank();
        var durationMs = body.DurationMs is > 0 ? body.DurationMs.Value : deezerTrack?.DurationMs ?? 0;

        // Re-validate a supplied SourceUrl through the parser rather than trusting the client —
        // yt-dlp downloads exactly what it's handed, so only accept a recognized YouTube URL and
        // re-canonicalize it. Spotify imports carry a track id and no SourceUrl.
        string? sourceUrl = null;
        string? youTubeVideoId = null;
        var spotifyTrackId = string.IsNullOrWhiteSpace(body.SpotifyTrackId) ? null : body.SpotifyTrackId!.Trim();
        if (spotifyTrackId is not null && !LibraryOwner.Owns(currentUser.UserId) && !ArchiveFormat.IsSpotifyId(spotifyTrackId))
            return MemberRequests.SpotifyTrackIdRefusal();
        if (!string.IsNullOrWhiteSpace(body.SourceUrl))
        {
            if (!ImportUrlParser.TryParse(body.SourceUrl, out var kind, out var vid) || kind != ImportUrlKind.YouTube)
                return Results.BadRequest(new { error = "invalid_url", message = "Source URL must be a valid YouTube link." });
            sourceUrl = ImportUrlParser.YouTubeWatchUrl(vid);
            youTubeVideoId = vid;

            // Establish that a member's direct YouTube video is open to everybody before queueing it, so a
            // video readable only by the library owner's cookies cannot be imported by id.
            if (!LibraryOwner.Owns(currentUser.UserId))
            {
                var probe = youTubeProbe is null ? null : await youTubeProbe.ProbeAsync(sourceUrl, currentUser.UserId, ct);
                if (probe is not { Ok: true })
                {
                    return Results.Problem(
                        title: "Video not available",
                        detail: MemberRequests.UnreadableVideo(probe ?? YouTubeProbeOutcome.Failed(null, null)),
                        statusCode: StatusCodes.Status422UnprocessableEntity,
                        extensions: new Dictionary<string, object?> { ["errorCode"] = "youtube_video_unavailable" });
                }
            }
        }

        if (spotifyTrackId is null && sourceUrl is null && deezerTrackId is null)
            return Results.BadRequest(new { error = "no_source", message = "Provide a Spotify track id, a Deezer track id or a YouTube source URL." });

        var ownerId = currentUser.UserId;
        var now = DateTime.UtcNow;
        // The downloader fetches the cover from the server, so only the library owner may name one
        // (and only from an allowlisted artwork CDN); anyone else's is the artwork the server itself
        // found for the track.
        string? coverUrl;
        if (LibraryOwner.Owns(ownerId))
        {
            var requestedCoverUrl = body.CoverUrl?.Trim().NullIfBlank();
            if (requestedCoverUrl is not null && !ArtworkCdnHosts.Allows(requestedCoverUrl))
                return Results.BadRequest(new { error = "invalid_cover_url", message = "Cover URL must be an HTTPS link from a supported artwork CDN." });
            coverUrl = requestedCoverUrl ?? deezerTrack?.CoverUrl?.Trim().NullIfBlank();
        }
        else
        {
            coverUrl = deezerTrack?.CoverUrl.NullIfBlank()
                ?? (youTubeVideoId is null ? null : ImportUrlParser.YouTubeThumbnailUrl(youTubeVideoId));
        }
        // Music videos are the library owner's alone, whatever anyone else's request says.
        var downloadMusicVideo = LibraryOwner.Owns(ownerId) ? body.DownloadMusicVideo : false;

        // The ISRC only identifies a track here when Deezer vouched for it; a client-typed one is not a key.
        var keys = new ImportTrackKeys(sourceUrl, youTubeVideoId, spotifyTrackId, deezerTrackId, VouchedIsrc: deezerTrack?.Isrc.NullIfBlank());
        var track = new ImportedTrack(keys, title, artist, album, isrc, durationMs, coverUrl, downloadMusicVideo);

        // Idempotent: re-importing the same track requeues the existing row instead of piling up
        // duplicates (matches the wishlist's per-track dedupe on sync) — including a video a
        // synced YouTube playlist already put on the wishlist.
        // Read under the claim lock, so the worker cannot claim another account's row between this
        // read and the requeue below (see the Downloading check there).
        using var claim = await WishlistDownloadProcessor.LockClaimsAsync(currentUser.UserId, ct);
        var holder = QuotaHolder.Of(currentUser);
        using var admission = await MemberQuotas.AdmitRequestsAsync(db, opts, holder, ct);
        var match = keys.Match(await db.WishlistItems.Include(w => w.DownloadedSong).Where(keys.SharesAKey()).ToListAsync(ct));
        var existing = match.Item;
        if (existing is { Status: WishlistItemStatus.Downloaded, DownloadedSongId: null, DownloadedFilePath: { } file })
            match = match with
            {
                SongWasRemoved = await db.Songs.IgnoreQueryFilters()
                    .AnyAsync(s => s.OwnerUserId == currentUser.UserId && s.SourcePath == file && s.DeletedAtUtc != null, ct),
            };

        if (existing is not null && (hasWishes && match.HasItsSong(now) || match.LeavesTheRowAlone && !(hasWishes && match.SongIsGone(now))))
        {
            existing.DeezerTrackId ??= deezerTrackId;
            await db.SaveChangesAsync(ct);
            await KeepWishesAsync(existing.Id);
            return Results.Ok(new { wishlistItemId = existing.Id, jobStarted = false, jobId = (Guid?)null, status = existing.Status.ToString() });
        }

        // Another account's download keeps its row Downloading until it is done; requeueing it would
        // let the request be removed while it runs. Importing it again changes nothing then.
        if (!LibraryOwner.Owns(ownerId) && existing?.Status == WishlistItemStatus.Downloading)
        {
            await KeepWishesAsync(existing.Id);
            return Results.Ok(new { wishlistItemId = existing.Id, jobStarted = false, jobId = (Guid?)null, status = existing.Status.ToString() });
        }

        if (existing is null || MemberQuotas.RequeueAdds(existing))
        {
            var room = admission.Room;
            if (room.IsFull && existing is not null)
                room = await MemberQuotas.RequestsAsync(db, opts, holder, ct, excludingItemId: existing.Id);
            if (room.IsFull)
                return MemberQuotas.RequestRefusal(room);
        }

        WishlistItem item;
        if (existing is not null)
        {
            track.Requeue(existing, now);
            item = existing;
        }
        else
        {
            item = track.ToNewItem(ownerId, now);
            db.WishlistItems.Add(item);
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException) when (deezerTrackId is not null && existing is null)
        {
            // Another import of this Deezer track saved first (the id is unique per owner): that row
            // is the answer.
            db.ChangeTracker.Clear();
            var winner = await db.WishlistItems.AsNoTracking().FirstOrDefaultAsync(w => w.DeezerTrackId == deezerTrackId, ct);
            if (winner is null)
                throw;
            await KeepWishesAsync(winner.Id);
            return Results.Json(
                new { wishlistItemId = winner.Id, jobStarted = false, jobId = (Guid?)null, status = winner.Status.ToString() },
                statusCode: StatusCodes.Status202Accepted);
        }

        await KeepWishesAsync(item.Id);

        // Kick a download sweep now. If another job is running, TryStartJob fails and the item
        // stays Pending — it's picked up when the current job finishes (auto-sweep) or on the
        // next manual "Download" trigger.
        var jobStarted = DownloadKick.For(jobManager, ownerId, out var jobId);

        return Results.Json(
            new { wishlistItemId = item.Id, jobStarted, jobId = jobStarted ? jobId : (Guid?)null, status = item.Status.ToString() },
            statusCode: StatusCodes.Status202Accepted);
    }

    internal static async Task<IResult> UploadAudio(
        HttpRequest request,
        IBrowserUploadService uploadService,
        ICurrentUserAccessor currentUser,
        IOptionsMonitor<MusicEnricherOptions> options,
        CancellationToken ct)
    {
        var opts = options.CurrentValue;
        var showsHostDetails = HostDetails.VisibleTo(currentUser.User);

        if (string.IsNullOrWhiteSpace(opts.ResolvedUploadDirectory))
            return Results.Conflict(new
            {
                error = "no_upload_directory",
                message = showsHostDetails
                    ? "No upload directory is configured (MusicEnricher:UploadDirectory or MusicEnricher:DownloadDirectory)."
                    : "Audio uploads are not configured on this server.",
            });

        var maxBytes = opts.MaxBrowserUploadBytes;
        // Allow small headroom for multipart boundary headers while enforcing the exact maxBytes cap
        // on the uploaded file itself below.
        const long multipartOverheadBytes = 64 * 1024;
        var maxRequestBytes = maxBytes <= long.MaxValue - multipartOverheadBytes
            ? maxBytes + multipartOverheadBytes
            : long.MaxValue;

        var bodySizeFeature = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySizeFeature is { IsReadOnly: false })
            bodySizeFeature.MaxRequestBodySize = maxRequestBytes;
        request.HttpContext.Features.Set<IFormFeature>(new FormFeature(request, new FormOptions
        {
            MultipartBodyLengthLimit = maxRequestBytes,
        }));

        if (!request.HasFormContentType)
            return Results.BadRequest(new
            {
                error = "multipart_required",
                message = "Upload must be sent as multipart/form-data.",
            });

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
        {
            return Results.Json(
                new
                {
                    error = "file_too_large",
                    message = $"File exceeds the maximum upload size ({FormatMegabytes(maxBytes)}).",
                },
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        var file = form.Files.GetFile("file") ?? (form.Files.Count > 0 ? form.Files[0] : null);
        if (file is null)
            return Results.BadRequest(new
            {
                error = "file_required",
                message = "Select an audio file to upload.",
            });

        if (file.Length == 0)
            return Results.BadRequest(new
            {
                error = "empty_file",
                message = "The uploaded file is empty.",
            });

        if (file.Length > maxBytes)
            return Results.Json(
                new
                {
                    error = "file_too_large",
                    message = $"File exceeds the maximum upload size ({FormatMegabytes(maxBytes)}).",
                },
                statusCode: StatusCodes.Status413PayloadTooLarge);

        if (BrowserUploadService.NormalizeExtension(file.FileName) is null)
            return Results.UnprocessableEntity(new
            {
                error = "unsupported_format",
                message = "Unsupported format. Supported formats: FLAC, MP3, M4A, OGG, WAV, WMA, AAC, OPUS, AIFF.",
            });

        try
        {
            await using var stream = file.OpenReadStream();
            var result = await uploadService.StageAndTriggerScanAsync(file.FileName, stream, ct);
            return Results.Json(
                new ImportUploadResponse(
                    FileName: result.FileName,
                    StoredFileName: result.StoredFileName,
                    SizeBytes: result.SizeBytes,
                    ScanTriggered: result.ScanTriggered,
                    ScanJobId: result.ScanJobId),
                statusCode: StatusCodes.Status202Accepted);
        }
        catch (BrowserUploadException ex) when (ex.Kind == BrowserUploadFailureKind.NoUploadDirectory)
        {
            return Results.Conflict(new
            {
                error = "no_upload_directory",
                message = showsHostDetails
                    ? "No upload directory is configured (MusicEnricher:UploadDirectory or MusicEnricher:DownloadDirectory)."
                    : "Audio uploads are not configured on this server.",
            });
        }
        catch (BrowserUploadException ex) when (ex.Kind == BrowserUploadFailureKind.DirectoryNotWritable)
        {
            return Results.Conflict(new
            {
                error = "upload_directory_not_writable",
                message = showsHostDetails
                    ? "The configured upload directory is not writable."
                    : "Uploads are temporarily unavailable on this server.",
            });
        }
        catch (BrowserUploadException ex) when (ex.Kind == BrowserUploadFailureKind.UnsupportedFormat)
        {
            return Results.UnprocessableEntity(new
            {
                error = "unsupported_format",
                message = ex.Message,
            });
        }
    }

    private static string FormatMegabytes(long bytes) =>
        $"{Math.Round(bytes / (1024d * 1024d))} MB";

    private static string FirstFilled(string? preferred, string? fallback) =>
        !string.IsNullOrWhiteSpace(preferred) ? preferred.Trim() : fallback?.Trim() ?? "";
}

public sealed record ImportUploadResponse(
    string FileName,
    string StoredFileName,
    long SizeBytes,
    bool ScanTriggered,
    Guid? ScanJobId);

public sealed record ImportResolveRequest(string? Url);

public sealed record ImportResolveResponse(
    string Source,
    string Title,
    string Artist,
    string? Album,
    int DurationMs,
    string? CoverUrl,
    string? SpotifyTrackId,
    string? Isrc,
    string? SourceUrl);

public sealed record ImportTrackRequest(
    string? Title,
    string? Artist,
    string? Album,
    int? DurationMs,
    string? CoverUrl,
    string? SpotifyTrackId,
    string? Isrc,
    string? SourceUrl,
    // "Also download the music video" — null follows MusicEnricher:DownloadMusicVideos.
    bool? DownloadMusicVideo = null,
    // A catalog pick: the server fills what the rest of the body leaves blank from Deezer.
    string? DeezerTrackId = null,
    // What to do with the song once it is in the library, which may be at once.
    bool Like = false,
    int? PlaylistId = null);
