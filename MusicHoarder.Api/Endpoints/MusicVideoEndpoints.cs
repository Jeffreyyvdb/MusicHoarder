using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Import;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Sharing;
using Microsoft.Extensions.Options;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// Music video ("clip") endpoints: info + range-enabled stream for the player's video backdrop, and
/// owner-only fetch/offset/delete management. Reads rely on the per-user query filter (a foreign
/// song id resolves to 404) so the demo account can watch; mutations are owner-only.
/// </summary>
public static partial class MusicVideoEndpoints
{
    public static IEndpointRouteBuilder MapMusicVideoEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/songs/{id:int}/video", GetVideoInfo)
            .WithName("GetSongVideo")
            .WithSummary("Sync + status info for the song's music video (404 when none is attached).")
            .WithTags("MusicVideos");
        app.MapGet("/songs/{id:int}/video/stream", StreamVideo)
            .WithName("StreamSongVideo")
            .WithSummary("Range-enabled mp4 stream of the song's music video, played muted behind the player.")
            .WithTags("MusicVideos");
        app.MapGet("/musicvideos/audit", AuditStoredVideos)
            .WithName("AuditStoredMusicVideos")
            .WithSummary("Measure the music videos already on disk and report which are static album covers, with the disk they occupy.")
            .WithTags("MusicVideos")
            .RequireAdmin();
        app.MapPost("/songs/{id:int}/video/fetch", FetchVideo)
            .WithName("FetchSongVideo")
            .WithSummary("Queue a background YouTube fetch of this song's music video (optional exact URL; otherwise searches by artist/title). Poll the info endpoint for progress.")
            .WithTags("MusicVideos")
            .RequireAdmin();
        app.MapGet("/songs/{id:int}/video/candidates", GetVideoCandidates)
            .WithName("GetSongVideoCandidates")
            .WithSummary("The ranked music-video candidates for this song, without downloading anything: the remembered list when there is one (prefetched for new songs), else a YouTube search (?refresh=true always searches). Missing motion verdicts come from the per-candidate probe endpoint.")
            .WithTags("MusicVideos")
            .RequireAdmin();
        app.MapGet("/songs/{id:int}/video/probe/{videoId}", ProbeVideoCandidate)
            .WithName("ProbeSongVideoCandidate")
            .WithSummary("Measure one candidate on demand — for a hit ranked past the automatic probe budget.")
            .WithTags("MusicVideos")
            .RequireAdmin();
        app.MapGet("/songs/{id:int}/video/thumbnail/{videoId}", GetCandidateThumbnail)
            .WithName("GetSongVideoCandidateThumbnail")
            .WithSummary("Proxies a candidate's YouTube still, so the picker never makes the browser talk to YouTube directly.")
            .WithTags("MusicVideos")
            .RequireAdmin();
        app.MapPatch("/songs/{id:int}/video/offset", SetVideoOffset)
            .WithName("SetSongVideoOffset")
            .WithSummary("Manually nudge the audio↔video sync offset (videoTime = audioTime + offsetMs/1000), or reset to automatic re-alignment.")
            .WithTags("MusicVideos")
            .RequireAdmin();
        app.MapDelete("/songs/{id:int}/video", DeleteVideo)
            .WithName("DeleteSongVideo")
            .WithSummary("Remove the song's music video (deletes the downloaded file).")
            .WithTags("MusicVideos")
            .RequireAdmin();
        return app;
    }

    /// <param name="Letterbox">
    /// Height of each black bar baked into the top and bottom of the frame, as a share of the frame;
    /// <paramref name="Pillarbox"/> is the width of each bar at the sides. The backdrop crops them
    /// when it fills the screen with the video. Null until the file has been measured, which the
    /// players read as "no bars".
    /// </param>
    public record VideoInfoDto(
        string Status,
        int SyncOffsetMs,
        string SyncSource,
        double? SyncConfidence,
        int? DurationSeconds,
        string? YouTubeVideoId,
        DateTime FetchedAtUtc,
        string? LastError,
        bool FileMissing,
        double? Letterbox,
        double? Pillarbox);

    /// <param name="includeDiagnostics">
    /// Whether <c>LastError</c> may be returned. Defaults to FALSE so callers are safe by
    /// omission — only pass true for a song the requester owns.
    ///
    /// <para>
    /// <c>LastError</c> is a yt-dlp stderr tail, which routinely embeds local filesystem paths and
    /// resolved URLs. It is actionable to whoever can act on it (the library owner, who gets a
    /// re-fetch button) and is pure internal detail to anyone else.
    /// </para>
    /// </param>
    // Internal (not private) so SharedLibraryEndpoints can serve the identical, path-free shape
    // for grant-scoped songs — same reuse contract as StreamVideoFileAsync below.
    internal static async Task<VideoInfoDto> ToDtoAsync(
        SongMusicVideo v,
        CancellationToken ct,
        bool includeDiagnostics = false)
    {
        var fileMissing = false;
        if (v.Status == MusicVideoStatus.Ready)
        {
            if (string.IsNullOrEmpty(v.FilePath))
            {
                fileMissing = true;
            }
            else
            {
                var filePath = v.FilePath;
                fileMissing = !await SongsEndpoints.RunMediaIoAsync(() => File.Exists(filePath), ct);
            }
        }

        return new VideoInfoDto(
            v.Status.ToString(),
            v.SyncOffsetMs,
            v.SyncSource.ToString(),
            v.SyncConfidence,
            v.DurationSeconds,
            v.YouTubeVideoId,
            v.FetchedAtUtc,
            includeDiagnostics ? v.LastError : null,
            // A Ready row whose mp4 vanished (volume moved, manual cleanup) would otherwise report
            // healthy while the stream endpoint 404s — the UI needs to offer a refetch, not a black
            // backdrop.
            FileMissing: fileMissing,
            Letterbox: v.LetterboxFraction,
            Pillarbox: v.PillarboxFraction);
    }

    /// <summary>
    /// The video row for a song the caller may read — their own, or one shared with them.
    ///
    /// <para>
    /// Two steps, and the order is the security property: authorize the SONG through
    /// <see cref="ILibraryScopeResolver"/> first, then read the video row with the tenancy filter
    /// bypassed. The bypass is required because <see cref="SongMusicVideo"/> is scoped by its
    /// parent song's owner, so a filtered read returns nothing for a grantee and every shared
    /// track reports "no video". It is safe only because the song was already authorized.
    /// </para>
    /// </summary>
    private static async Task<(SongMusicVideo? Video, bool ShowsHostDetails)> ResolveVideoAsync(
        int id, MusicHoarderDbContext db, ILibraryScopeResolver scopeResolver, CancellationToken ct)
    {
        var slice = await scopeResolver.ResolveSongSliceAsync(db, id, ct);
        if (slice is null) return (null, false);

        var video = await db.SongMusicVideos.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(v => v.SongId == id && v.PurgedAtUtc == null, ct);
        return (video, slice.ShowsHostDetails);
    }

    internal static async Task<IResult> GetVideoInfo(
        int id, MusicHoarderDbContext db, ILibraryScopeResolver scopeResolver, CancellationToken ct)
    {
        var (video, showsHostDetails) = await ResolveVideoAsync(id, db, scopeResolver, ct);
        return video is null
            ? Results.NotFound(new { message = "No music video for this song." })
            : Results.Ok(await ToDtoAsync(video, ct, includeDiagnostics: showsHostDetails));
    }

    internal static async Task<IResult> StreamVideo(
        int id, MusicHoarderDbContext db, ILibraryScopeResolver scopeResolver, CancellationToken ct)
    {
        var (video, _) = await ResolveVideoAsync(id, db, scopeResolver, ct);
        return await StreamVideoFileAsync(video, ct);
    }

    /// <summary>
    /// Range-enabled mp4 stream for an already-authorized video row (shared with the anonymous
    /// share surface); 404 unless the video is Ready with an existing file.
    /// </summary>
    internal static async Task<IResult> StreamVideoFileAsync(SongMusicVideo? video, CancellationToken ct)
    {
        if (video is not { Status: MusicVideoStatus.Ready, FilePath: { Length: > 0 } filePath })
            return Results.NotFound(new { message = "No music video file for this song." });

        var stream = await SongsEndpoints.RunMediaIoAsync(
            () => SongsEndpoints.TryOpenMediaReadStream(filePath, ct),
            ct,
            onCanceled: static s => s?.Dispose());

        if (stream is null)
            return Results.NotFound(new { message = "No music video file for this song." });

        return Results.Stream(stream, contentType: "video/mp4", enableRangeProcessing: true);
    }

    public record VideoCandidateDto(
        string VideoId,
        string Title,
        string Channel,
        int? DurationSeconds,
        int Score,
        string Motion,
        long? EstimatedBytes,
        bool SquareSource,
        bool HasThumbnail,
        bool IsCurrent);

    /// <summary>
    /// The ranked candidates. A list remembered for this song (<see cref="MusicVideoCandidateCache"/>:
    /// searched ahead of time by the background prefetch, or by an earlier open) is served at once,
    /// with whatever was measured about each candidate; <paramref name="refresh"/> searches again.
    /// Otherwise one flat search runs, and nothing is probed inline: this is a synchronous request
    /// behind a reverse proxy, and probing three candidates inline is what made it exceed a 100 s
    /// gateway timeout in production. The caller fills in missing verdicts through
    /// <see cref="ProbeVideoCandidate"/>, one request per candidate, which records each verdict in the
    /// remembered list.
    /// </summary>
    internal static async Task<IResult> GetVideoCandidates(
        int id,
        bool? refresh,
        MusicHoarderDbContext db,
        MusicVideoCandidateCache cache,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct,
        IProviderRegistry? providerRegistry = null)
    {
        var song = await db.Songs.AsNoTracking()
            .OnlyLibraryOwner()
            .FirstOrDefaultAsync(s => s.Id == id && s.DeletedAtUtc == null, ct);
        if (song is null)
            return Results.NotFound(new { message = $"Song with id {id} not found." });

        // Offer the currently attached video alongside the alternatives — seeing that what you have
        // is the static one is the whole point of the picker.
        var current = await db.SongMusicVideos.AsNoTracking()
            .Where(v => v.SongId == id && v.PurgedAtUtc == null)
            .Select(v => v.YouTubeVideoId)
            .FirstOrDefaultAsync(ct);

        var remembered = refresh == true ? null : await cache.GetAsync(db, song, ct);
        if (remembered is null
            && providerRegistry is not null
            && !await providerRegistry.IsEnabledAsync(ProviderModuleIds.MusicVideoYouTube, ct))
        {
            return Results.Json(
                new { error = "provider_disabled", message = "YouTube music video provider is switched off in Settings." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        var list = remembered ?? await cache.SearchAsync(db, song, current, probeTop: false, ct);

        var candidates = list.Candidates.ToList();
        // A list searched before this video was attached does not name it: put it first, as the
        // search does for a pinned video (described once the caller probes it).
        if (current is not null && candidates.All(c => c.VideoId != current))
            candidates.Insert(0, new CachedVideoCandidate(
                current, "", "", null, 0, HasThumbnail: false, MusicVideoMotion.Unknown, null, false));

        return Results.Ok(new VideoCandidatesDto(
            ProbeLimit: options.Value.MusicVideoProbeCandidates,
            Candidates: [.. candidates.Select(c => new VideoCandidateDto(
                c.VideoId,
                c.Title,
                c.Channel,
                c.DurationSeconds,
                c.Score,
                c.Motion.ToString(),
                c.EstimatedBytes,
                c.SquareSource,
                c.HasThumbnail,
                IsCurrent: c.VideoId == current))],
            SearchedAtUtc: list.SearchedAtUtc,
            Remembered: remembered is not null));
    }

    /// <summary>
    /// Measures a single candidate the list did not probe. The picker probes only its top few
    /// up-front (each costs a metadata call and a sprite sheet), so this backs the per-row check for
    /// anything further down that the owner is actually considering. The verdict is remembered with
    /// the song's candidate list, so it is measured once.
    /// </summary>
    internal static async Task<IResult> ProbeVideoCandidate(
        int id,
        string videoId,
        MusicHoarderDbContext db,
        IMusicVideoProbe probe,
        MusicVideoCandidateCache cache,
        CancellationToken ct,
        IProviderRegistry? providerRegistry = null)
    {
        if (providerRegistry is not null
            && !await providerRegistry.IsEnabledAsync(ProviderModuleIds.MusicVideoYouTube, ct))
        {
            return Results.Json(
                new { error = "provider_disabled", message = "YouTube music video provider is switched off in Settings." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (!YouTubeVideoIdRegex().IsMatch(videoId))
            return Results.BadRequest(new { message = "Not a YouTube video id." });

        var exists = await db.Songs.AsNoTracking()
            .OnlyLibraryOwner()
            .AnyAsync(s => s.Id == id && s.DeletedAtUtc == null, ct);
        if (!exists)
            return Results.NotFound(new { message = $"Song with id {id} not found." });

        var result = await probe.ProbeAsync(videoId, ct);
        await cache.RecordProbeAsync(db, id, result, ct);
        return Results.Ok(new VideoCandidateDto(
            result.VideoId,
            result.Title,
            result.Channel,
            result.DurationSeconds,
            Score: 0, // this endpoint measures one video; ranking belongs to the list
            result.Motion.ToString(),
            result.EstimatedBytes,
            result.SquareSource,
            HasThumbnail: true,
            IsCurrent: false));
    }

    /// <summary>
    /// A candidate's YouTube still, fetched server-side. The id is matched against YouTube's own
    /// alphabet before it reaches a URL, so this cannot be steered at another host.
    /// </summary>
    internal static async Task<IResult> GetCandidateThumbnail(
        int id, string videoId, IHttpClientFactory httpClientFactory, CancellationToken ct)
    {
        if (!YouTubeVideoIdRegex().IsMatch(videoId))
            return Results.BadRequest(new { message = "Not a YouTube video id." });

        var client = httpClientFactory.CreateClient();
        foreach (var variant in new[] { "hqdefault", "mqdefault" })
        {
            try
            {
                using var response = await client.GetAsync($"https://i.ytimg.com/vi/{videoId}/{variant}.jpg", ct);
                if (!response.IsSuccessStatusCode)
                    continue;
                var bytes = await response.Content.ReadAsByteArrayAsync(ct);
                if (bytes.Length < 1024)
                    continue; // placeholder/soft-404
                return Results.File(bytes, "image/jpeg");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                // Try the next variant, then give up — a missing still is cosmetic.
            }
        }
        return Results.NotFound(new { message = "No thumbnail available." });
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{5,24}$")]
    private static partial Regex YouTubeVideoIdRegex();

    /// <param name="ProbeLimit">
    /// How many of the leading candidates the caller should measure without being asked. The server
    /// no longer probes them itself, but it still owns the budget.
    /// </param>
    /// <param name="SearchedAtUtc">When the list was searched.</param>
    /// <param name="Remembered">Served from the remembered list rather than searched just now.</param>
    public record VideoCandidatesDto(
        int ProbeLimit, List<VideoCandidateDto> Candidates, DateTime SearchedAtUtc, bool Remembered);

    public record VideoAuditRowDto(
        int SongId,
        string? Artist,
        string? Title,
        string Motion,
        double? MedianFrameDelta,
        long FileBytes,
        int? DurationSeconds,
        string? YouTubeVideoId);

    public record VideoAuditDto(
        int Measured,
        int StaticCount,
        long StaticBytes,
        long TotalBytes,
        bool More,
        List<VideoAuditRowDto> Rows,
        int? LastSongId = null);

    /// <summary>
    /// Measures the videos already downloaded, so covers acquired before anything checked them can
    /// be found and removed. Read-only: it reports what each video is and what it costs, and leaves
    /// deleting to the existing per-song endpoint.
    /// </summary>
    internal static async Task<IResult> AuditStoredVideos(
        MusicHoarderDbContext db,
        IMusicVideoFileAnalyzer analyzer,
        int? limit,
        CancellationToken ct,
        int? afterSongId = null)
    {
        // Each row costs an ffmpeg keyframe decode. Kept modest for the same reason the candidate
        // search no longer probes: this is a synchronous request behind a reverse proxy, and the
        // caller pages through with `more` and `afterSongId` rather than waiting on the whole library.
        var take = Math.Clamp(limit ?? 50, 1, 200);

        // IgnoreQueryFilters is NOT used here: the audit is an owner tool over the caller's own
        // library, so the ambient tenant filter is exactly the scope wanted.
        var videos = await db.SongMusicVideos.AsNoTracking()
            .Where(v => v.Status == MusicVideoStatus.Ready && v.FilePath != null && v.PurgedAtUtc == null
                && v.Song.DeletedAtUtc == null
                && (afterSongId == null || v.SongId > afterSongId))
            .OrderBy(v => v.SongId)
            .Select(v => new
            {
                v.SongId,
                v.FilePath,
                v.DurationSeconds,
                v.YouTubeVideoId,
                v.Song.Artist,
                v.Song.Title,
            })
            .Take(take + 1)
            .ToListAsync(ct);

        var more = videos.Count > take;
        if (more)
            videos.RemoveAt(videos.Count - 1);

        // ffmpeg is the cost here, so bound the fan-out rather than starting one process per row.
        var gate = new SemaphoreSlim(4);
        var rows = await Task.WhenAll(videos.Select(async v =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var motion = await analyzer.AnalyzeAsync(v.FilePath!, ct);
                long bytes = 0;
                try { bytes = new FileInfo(v.FilePath!).Length; }
                catch (IOException) { /* size is informational */ }
                return new VideoAuditRowDto(
                    v.SongId, v.Artist, v.Title,
                    (motion?.Motion ?? MusicVideoMotion.Unknown).ToString(),
                    motion?.MedianFrameDelta, bytes, v.DurationSeconds, v.YouTubeVideoId);
            }
            finally
            {
                gate.Release();
            }
        }));

        var ordered = rows
            // Static first, and within each group the biggest offenders first — that is the order
            // someone reclaiming disk wants to work down.
            .OrderByDescending(r => r.Motion == nameof(MusicVideoMotion.Static))
            .ThenByDescending(r => r.FileBytes)
            .ToList();

        return Results.Ok(new VideoAuditDto(
            Measured: ordered.Count(r => r.Motion != nameof(MusicVideoMotion.Unknown)),
            StaticCount: ordered.Count(r => r.Motion == nameof(MusicVideoMotion.Static)),
            StaticBytes: ordered.Where(r => r.Motion == nameof(MusicVideoMotion.Static)).Sum(r => r.FileBytes),
            TotalBytes: ordered.Sum(r => r.FileBytes),
            More: more,
            Rows: ordered,
            LastSongId: videos.Count > 0 ? videos[^1].SongId : null));
    }

    public record FetchVideoRequest(string? Url);

    internal static async Task<IResult> FetchVideo(
        int id, FetchVideoRequest? request, MusicHoarderDbContext db, MusicVideoChannel channel, CancellationToken ct,
        IProviderRegistry? providerRegistry = null)
    {
        if (providerRegistry is not null
            && !await providerRegistry.IsEnabledAsync(ProviderModuleIds.MusicVideoYouTube, ct))
        {
            return Results.Json(
                new { error = "provider_disabled", message = "YouTube music video provider is switched off in Settings." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var song = await db.Songs.AsNoTracking().OnlyLibraryOwner()
            .FirstOrDefaultAsync(s => s.Id == id && s.DeletedAtUtc == null, ct);
        if (song is null)
            return Results.NotFound(new { message = $"Song with id {id} not found." });

        string? pinnedVideoId = null;
        if (!string.IsNullOrWhiteSpace(request?.Url))
        {
            if (!ImportUrlParser.TryParse(request.Url, out var kind, out var videoId) || kind != ImportUrlKind.YouTube)
                return Results.BadRequest(new { message = "Not a recognizable YouTube URL." });
            pinnedVideoId = videoId;
        }

        var video = await MusicVideoFetchQueue.RequestAsync(db, channel, id, pinnedVideoId, ct);
        return Results.Accepted(value: await ToDtoAsync(video, ct, includeDiagnostics: true));
    }

    public record SetOffsetRequest(int? OffsetMs, bool? ResetToAuto);

    internal static async Task<IResult> SetVideoOffset(
        int id, SetOffsetRequest request, MusicHoarderDbContext db, MusicVideoChannel channel, CancellationToken ct)
    {
        var video = await db.SongMusicVideos
            .FirstOrDefaultAsync(v => v.SongId == id && v.Song.DeletedAtUtc == null && v.PurgedAtUtc == null, ct);
        if (video is null)
            return Results.NotFound(new { message = "No music video for this song." });

        if (request.ResetToAuto == true)
        {
            // The worker aligns only the library owner's videos; reset another's and nothing would re-align it.
            if (!await db.Songs.OnlyLibraryOwner().AnyAsync(s => s.Id == id, ct))
                return Results.Conflict(new { message = "Automatic alignment is only available for the library owner's songs." });
            video.SyncOffsetMs = 0;
            video.SyncSource = MusicVideoSyncSource.Unaligned;
            video.SyncConfidence = null;
            await db.SaveChangesAsync(ct);
            channel.Enqueue(new MusicVideoWorkItem(id, MusicVideoWorkKind.Align));
            return Results.Ok(await ToDtoAsync(video, ct, includeDiagnostics: true));
        }

        if (request.OffsetMs is not { } offsetMs)
            return Results.BadRequest(new { message = "offsetMs (or resetToAuto) is required." });

        // ±10 min bounds out fat-fingered values while allowing any realistic intro/edit shift.
        video.SyncOffsetMs = Math.Clamp(offsetMs, -600_000, 600_000);
        video.SyncSource = MusicVideoSyncSource.Manual;
        video.SyncConfidence = null;
        await db.SaveChangesAsync(ct);
        return Results.Ok(await ToDtoAsync(video, ct, includeDiagnostics: true));
    }

    internal static async Task<IResult> DeleteVideo(int id, MusicHoarderDbContext db, CancellationToken ct)
    {
        var video = await db.SongMusicVideos
            .FirstOrDefaultAsync(v => v.SongId == id && v.PurgedAtUtc == null, ct);
        if (video is null)
            return Results.NotFound(new { message = "No music video for this song." });

        // The file and its thumbnail are managed artifacts under the videos directory — safe to
        // remove with the row.
        if (video.FilePath is not null)
        {
            foreach (var path in new[] { video.FilePath, Path.ChangeExtension(video.FilePath, ".jpg") })
            {
                try { if (File.Exists(path)) File.Delete(path); }
                catch (IOException) { /* orphan cleanup is best-effort */ }
                catch (UnauthorizedAccessException) { }
            }
        }

        db.SongMusicVideos.Remove(video);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }
}
