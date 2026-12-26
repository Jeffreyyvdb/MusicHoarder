using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Chat;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Sharing;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// Shareable song/album links. Two surfaces with very different auth postures:
///
/// <c>/api/shares</c> (owner-only) — create, list, and revoke share links, and read how often each
/// was opened and played.
///
/// <c>/api/share/{token}</c> (anonymous — allowlisted in <c>RequireAuthMiddleware</c>) — what the
/// link recipient hits. The token is the whole capability: every handler resolves it to a
/// <see cref="SongShare"/> row via <c>IgnoreQueryFilters()</c> (an anonymous request's EF filter
/// would return zero rows) and then re-scopes every song read to the share's own
/// <c>OwnerUserId</c> + song/album membership, so a token can never reach beyond what was shared.
/// </summary>
public static class SharesEndpoints
{
    public static IEndpointRouteBuilder MapSharesEndpoints(this IEndpointRouteBuilder app)
    {
        var owner = app.MapGroup("/api/shares").WithTags("Shares").RequireAdmin();
        owner.MapPost("", CreateShare)
            .WithName("CreateShare")
            .WithSummary("Create (or return the existing) share link for a song or its whole album.");
        owner.MapGet("", ListShares)
            .WithName("ListShares")
            .WithSummary("List the owner's active share links.");
        owner.MapDelete("/{id:int}", RevokeShare)
            .WithName("RevokeShare")
            .WithSummary("Revoke a share link; the URL stops working immediately.");
        owner.MapGet("/stats", ListShareStats)
            .WithName("ListShareStats")
            .WithSummary("Every share link the owner made, active and revoked, with open/visitor/play totals.");
        owner.MapGet("/{id:int}/stats", GetShareStats)
            .WithName("GetShareStats")
            .WithSummary("One share link's totals, opens per day, where visitors came from, and plays per track.");

        var pub = app.MapGroup("/api/share").WithTags("Shares");
        pub.MapGet("/{token}", GetSharePayload)
            .WithName("GetSharePayload")
            .WithSummary("Anonymous: the shared song/album's playable tracklist and display metadata.");
        pub.MapGet("/{token}/songs/{id:int}/stream", StreamSharedSong)
            .WithName("StreamSharedSong");
        pub.MapGet("/{token}/songs/{id:int}/cover", GetSharedSongCover)
            .WithName("GetSharedSongCover");
        pub.MapGet("/{token}/songs/{id:int}/lyrics", GetSharedSongLyrics)
            .WithName("GetSharedSongLyrics");
        pub.MapGet("/{token}/songs/{id:int}/video/stream", StreamSharedSongVideo)
            .WithName("StreamSharedSongVideo");
        pub.MapPost("/{token}/visit", RecordShareVisit)
            .WithName("RecordShareVisit")
            .WithSummary("Anonymous beacon: the share page was opened. Counted by ShareVisitTracker.");
        pub.MapPost("/{token}/songs/{id:int}/play", RecordSharePlay)
            .WithName("RecordSharePlay")
            .WithSummary("Anonymous beacon: a shared track started playing. Counted by ShareVisitTracker.");

        return app;
    }

    public sealed record CreateShareRequest(
        int? SongId = null,
        string? Scope = null,
        string? Skin = null,
        int? PlaylistId = null,
        DateTime? ExpiresAtUtc = null,
        bool ClearExpiration = false);

    internal static async Task<IResult> CreateShare(
        CreateShareRequest body,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        CancellationToken ct)
    {
        var scope = SongShareFactory.ParseScope(body.Scope);
        var nowUtc = DateTime.UtcNow;
        var expiresAtUtc = SongShareFactory.NormalizeUtc(body.ExpiresAtUtc);
        if (expiresAtUtc is { } exp && exp <= nowUtc)
            return Results.BadRequest(new { message = "Expiration must be in the future." });

        var updateExpiration = body.ClearExpiration || expiresAtUtc is not null;
        var targetExpiration = body.ClearExpiration ? null : expiresAtUtc;

        if (scope == ShareScope.Playlist)
        {
            if (body.PlaylistId is not { } playlistId)
                return Results.BadRequest(new { message = "PlaylistId is required for playlist shares." });

            // Query filter scopes playlists to the current user, so this doubles as the ownership check.
            var playlist = await db.Playlists.AsNoTracking()
                .Include(p => p.WishlistSource)
                .FirstOrDefaultAsync(p => p.Id == playlistId, ct);
            if (playlist is null)
                return Results.NotFound(new { message = $"Playlist with id {playlistId} not found." });
            // A smart playlist is worked out from the whole library on every read, which every anonymous
            // cover and stream request of a share page would repeat; its rules would also publish songs
            // the owner has not seen in it yet.
            if (playlist.IsSmart)
                return Results.BadRequest(new { message = "A smart playlist can't be shared with a public link." });

            var playlistShare = await SongShareFactory.GetOrCreateAsync(
                db, currentUser.UserId, songId: null, playlistId, ShareScope.Playlist, nowUtc, ct, body.Skin,
                expiresAtUtc: targetExpiration, updateExpiration: updateExpiration);
            return Results.Ok(ToPlaylistShareView(playlistShare, PlaylistTitleOf(playlist)));
        }

        if (body.SongId is not { } songId)
            return Results.BadRequest(new { message = "SongId is required for song or album shares." });

        // Query filter scopes to the current user, so this doubles as the ownership check.
        var song = await db.Songs.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == songId && s.DeletedAtUtc == null, ct);
        if (song is null)
            return Results.NotFound(new { message = $"Song with id {songId} not found." });

        var share = await SongShareFactory.GetOrCreateAsync(
            db, currentUser.UserId, songId, playlistId: null, scope, nowUtc, ct, body.Skin,
            expiresAtUtc: targetExpiration, updateExpiration: updateExpiration);
        return Results.Ok(ToShareView(share, song));
    }

    internal static async Task<IResult> ListShares(MusicHoarderDbContext db, CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        var shares = await db.SongShares.AsNoTracking()
            .Where(s => s.RevokedAtUtc == null && (s.ExpiresAtUtc == null || s.ExpiresAtUtc > nowUtc))
            .OrderByDescending(s => s.CreatedAtUtc)
            .Select(s => new
            {
                s.Id,
                s.Token,
                Scope = s.Scope.ToString(),
                s.SongId,
                s.PlaylistId,
                s.Skin,
                s.CreatedAtUtc,
                s.ExpiresAtUtc,
                Title = s.Scope == ShareScope.Playlist
                    ? (s.Playlist != null
                        ? (s.Playlist.WishlistSource != null && s.Playlist.WishlistSource.Name != ""
                            ? s.Playlist.WishlistSource.Name
                            : s.Playlist.Name)
                        : "Playlist")
                    : (s.Song != null ? (s.Song.Title ?? s.Song.FileName) : ""),
                Artist = s.Song != null ? s.Song.Artist : null,
                Album = s.Song != null ? s.Song.Album : null,
            })
            .ToListAsync(ct);

        return Results.Ok(shares);
    }

    internal static async Task<IResult> RevokeShare(int id, MusicHoarderDbContext db, CancellationToken ct)
    {
        var share = await db.SongShares.FirstOrDefaultAsync(s => s.Id == id && s.RevokedAtUtc == null, ct);
        if (share is null)
            return Results.NotFound(new { message = $"Share with id {id} not found." });

        share.RevokedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    // ── Stats ───────────────────────────────────────────────────────────────────────────────

    /// <summary>A share link with its all-time counts — one row of the Share links page.</summary>
    public sealed record ShareStatsRow(
        int Id,
        string Token,
        string Scope,
        int? SongId,
        int? PlaylistId,
        DateTime CreatedAtUtc,
        DateTime? ExpiresAtUtc,
        DateTime? RevokedAtUtc,
        string Title,
        string? Artist,
        string? Album,
        int Views,
        int Visitors,
        int Plays,
        DateTime? LastViewedAtUtc);

    public sealed record ShareDailyPoint(DateOnly Date, int Views, int Visitors, int Plays);

    /// <summary>Opens by where they came from; a null <c>Source</c> is "direct or unknown".</summary>
    public sealed record ShareSourceCount(string? Source, int Views);

    public sealed record ShareTrackPlays(int SongId, string Title, int Plays);

    public sealed record ShareStatsDetail(
        ShareStatsRow Share,
        IReadOnlyList<ShareDailyPoint> Daily,
        IReadOnlyList<ShareSourceCount> Sources,
        IReadOnlyList<ShareTrackPlays> Tracks);

    private sealed record ShareTotals(int Views, int Plays, int Visitors, DateTime? LastViewedAtUtc)
    {
        public static readonly ShareTotals None = new(0, 0, 0, null);
    }

    /// <summary>
    /// The shape both stats reads share, before the counts are joined on. Revoked links stay listed:
    /// the numbers of a link you have since killed are still the answer to "did anyone open it".
    /// </summary>
    private static IQueryable<ShareStatsRow> ShareRows(MusicHoarderDbContext db, int? shareId = null) =>
        db.SongShares.AsNoTracking()
            .Where(s => shareId == null || s.Id == shareId)
            .OrderByDescending(s => s.CreatedAtUtc)
            .ThenByDescending(s => s.Id)
            .Select(s => new ShareStatsRow(
                s.Id,
                s.Token,
                s.Scope.ToString(),
                s.SongId,
                s.PlaylistId,
                s.CreatedAtUtc,
                s.ExpiresAtUtc,
                s.RevokedAtUtc,
                s.Scope == ShareScope.Playlist
                    ? (s.Playlist != null
                        ? (s.Playlist.WishlistSource != null && s.Playlist.WishlistSource.Name != ""
                            ? s.Playlist.WishlistSource.Name
                            : s.Playlist.Name)
                        : "Playlist")
                    : (s.Song != null ? (s.Song.Title ?? s.Song.FileName) : ""),
                s.Song != null ? s.Song.Artist : null,
                s.Song != null ? s.Song.Album : null,
                0,
                0,
                0,
                null));

    internal static async Task<IResult> ListShareStats(MusicHoarderDbContext db, CancellationToken ct)
    {
        var rows = await ShareRows(db).ToListAsync(ct);
        var totals = await LoadTotalsAsync(db, shareId: null, ct);
        return Results.Ok(rows.Select(r => WithTotals(r, totals)).ToList());
    }

    /// <param name="days">How many days the daily series covers, ending today (1–365, default 30).
    /// It never starts before the day the link was made.</param>
    /// <param name="tzOffsetMinutes">The caller's <c>Date.getTimezoneOffset()</c> (UTC minus local,
    /// in minutes), so "a day" is the owner's day rather than UTC's.</param>
    internal static async Task<IResult> GetShareStats(
        int id,
        MusicHoarderDbContext db,
        int? days,
        int? tzOffsetMinutes,
        CancellationToken ct)
    {
        // The query filter scopes to the caller's own links, so this doubles as the ownership check.
        var row = await ShareRows(db, id).FirstOrDefaultAsync(ct);
        if (row is null)
            return Results.NotFound(new { message = $"Share with id {id} not found." });

        var totals = await LoadTotalsAsync(db, id, ct);
        var share = WithTotals(row, totals);

        var visits = db.ShareVisits.AsNoTracking().Where(v => v.ShareId == id);

        var offset = TimeSpan.FromMinutes(Math.Clamp(tzOffsetMinutes ?? 0, -14 * 60, 14 * 60));
        var span = Math.Clamp(days ?? 30, 1, 365);
        var today = DateOnly.FromDateTime(DateTime.UtcNow - offset);
        var created = DateOnly.FromDateTime(row.CreatedAtUtc - offset);
        var first = today.AddDays(1 - span);
        if (created > first)
            first = created <= today ? created : today;
        var windowStartUtc = first.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) + offset;

        var recent = await visits
            .Where(v => v.OccurredAtUtc >= windowStartUtc)
            .Select(v => new { v.Kind, v.OccurredAtUtc, v.VisitorKey })
            .ToListAsync(ct);
        var byDay = recent.ToLookup(v => DateOnly.FromDateTime(v.OccurredAtUtc - offset));
        var daily = new List<ShareDailyPoint>();
        for (var day = first; day <= today; day = day.AddDays(1))
        {
            var hits = byDay[day].ToList();
            daily.Add(new ShareDailyPoint(
                day,
                hits.Count(v => v.Kind == ShareVisitKind.View),
                hits.Select(v => v.VisitorKey).Distinct().Count(),
                hits.Count(v => v.Kind == ShareVisitKind.Play)));
        }

        var sources = (await visits
                .Where(v => v.Kind == ShareVisitKind.View)
                .GroupBy(v => v.Source)
                .Select(g => new { Source = g.Key, Views = g.Count() })
                .ToListAsync(ct))
            .OrderByDescending(s => s.Views)
            .ThenBy(s => s.Source is null)
            .ThenBy(s => s.Source, StringComparer.OrdinalIgnoreCase)
            .Select(s => new ShareSourceCount(s.Source, s.Views))
            .ToList();

        var plays = await visits
            .Where(v => v.Kind == ShareVisitKind.Play && v.SongId != null)
            .GroupBy(v => v.SongId!.Value)
            .Select(g => new { SongId = g.Key, Plays = g.Count() })
            .ToListAsync(ct);
        var playedIds = plays.Select(p => p.SongId).ToList();
        var titles = await db.Songs.AsNoTracking()
            .Where(s => playedIds.Contains(s.Id))
            .Select(s => new { s.Id, Title = s.Title ?? s.FileName })
            .ToDictionaryAsync(s => s.Id, s => s.Title, ct);
        var tracks = plays
            .Select(p => new ShareTrackPlays(p.SongId, titles.GetValueOrDefault(p.SongId) ?? $"Song {p.SongId}", p.Plays))
            .OrderByDescending(t => t.Plays)
            .ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Results.Ok(new ShareStatsDetail(share, daily, sources, tracks));
    }

    /// <summary>All-time counts per share — every share of the caller's, or just <paramref name="shareId"/>.</summary>
    private static async Task<Dictionary<int, ShareTotals>> LoadTotalsAsync(
        MusicHoarderDbContext db,
        int? shareId,
        CancellationToken ct)
    {
        var visits = db.ShareVisits.AsNoTracking();
        if (shareId is { } only)
            visits = visits.Where(v => v.ShareId == only);

        var byKind = await visits
            .GroupBy(v => new { v.ShareId, v.Kind })
            .Select(g => new { g.Key.ShareId, g.Key.Kind, Count = g.Count(), Last = g.Max(v => v.OccurredAtUtc) })
            .ToListAsync(ct);
        var visitors = await visits
            .Select(v => new { v.ShareId, v.VisitorKey })
            .Distinct()
            .GroupBy(v => v.ShareId)
            .Select(g => new { ShareId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(v => v.ShareId, v => v.Count, ct);

        return byKind
            .GroupBy(k => k.ShareId)
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var views = g.FirstOrDefault(k => k.Kind == ShareVisitKind.View);
                    var plays = g.FirstOrDefault(k => k.Kind == ShareVisitKind.Play);
                    return new ShareTotals(
                        views?.Count ?? 0,
                        plays?.Count ?? 0,
                        visitors.GetValueOrDefault(g.Key),
                        views?.Last);
                });
    }

    private static ShareStatsRow WithTotals(ShareStatsRow row, IReadOnlyDictionary<int, ShareTotals> totals)
    {
        var t = totals.GetValueOrDefault(row.Id) ?? ShareTotals.None;
        return row with { Views = t.Views, Visitors = t.Visitors, Plays = t.Plays, LastViewedAtUtc = t.LastViewedAtUtc };
    }

    private static string PlaylistTitleOf(Playlist playlist) =>
        playlist.WishlistSource is not null && !string.IsNullOrWhiteSpace(playlist.WishlistSource.Name)
            ? playlist.WishlistSource.Name
            : playlist.Name;

    private static object ToShareView(SongShare share, SongMetadata song) => new
    {
        share.Id,
        share.Token,
        Scope = share.Scope.ToString(),
        share.SongId,
        share.PlaylistId,
        share.Skin,
        share.CreatedAtUtc,
        share.ExpiresAtUtc,
        Title = song.Title ?? song.FileName,
        song.Artist,
        song.Album,
    };

    private static object ToPlaylistShareView(SongShare share, string playlistTitle) => new
    {
        share.Id,
        share.Token,
        Scope = share.Scope.ToString(),
        share.SongId,
        share.PlaylistId,
        share.Skin,
        share.CreatedAtUtc,
        share.ExpiresAtUtc,
        Title = playlistTitle,
        Artist = (string?)null,
        Album = (string?)null,
    };

    // ── Anonymous surface ───────────────────────────────────────────────────────────────────

    internal static async Task<IResult> GetSharePayload(string token, MusicHoarderDbContext db, CancellationToken ct)
    {
        var share = await ResolveShareAsync(db, token, ct);
        if (share is null)
            return ShareNotFound();

        string? playlistTitle = null;
        List<ProjectedShareTrack> songs;
        if (share.Scope == ShareScope.Playlist)
        {
            var resolved = await ResolvePlaylistAsync(db, share, ct);
            if (resolved is null || resolved.Value.SongIds.Count == 0)
                return ShareNotFound();
            playlistTitle = resolved.Value.Title;
            songs = await LoadOrderedTracksAsync(db, share.OwnerUserId, resolved.Value.SongIds, ct);
        }
        else
        {
            songs = await LoadTracklistInScopeAsync(db, share, ct);
        }

        if (songs.Count == 0)
            return ShareNotFound();

        var shared = share.Scope == ShareScope.Playlist
            ? songs[0]
            : songs.First(s => s.Id == share.SongId);

        // Ready music videos ride along so the share page can play them as the backdrop. The sync
        // offset is the owner's curated alignment (audio is the master clock: videoTime =
        // audioTime + offsetMs/1000) — anonymous viewers get it read-only.
        var songIds = songs.Select(s => s.Id).ToList();
        var videos = await db.SongMusicVideos.IgnoreQueryFilters().AsNoTracking()
            .Where(v => songIds.Contains(v.SongId) && v.Status == MusicVideoStatus.Ready && v.FilePath != null
                && v.PurgedAtUtc == null)
            .ToDictionaryAsync(v => v.SongId, ct);

        return Results.Ok(new
        {
            Scope = share.Scope.ToString(),
            SharedSongId = share.SongId,
            Skin = share.Skin,
            Album = share.Scope == ShareScope.Playlist
                ? new { Title = (string?)null, Artist = (string?)null, Year = (int?)null }
                : new
                {
                    Title = shared.Album,
                    Artist = shared.AlbumArtist ?? shared.Artist,
                    shared.Year,
                },
            Playlist = share.Scope == ShareScope.Playlist
                ? new { Title = playlistTitle! }
                : null,
            Tracks = songs.Select(s =>
            {
                videos.TryGetValue(s.Id, out var video);
                var lyrics = s.Lyrics.ResolveDisplayFlags();

                return new
                {
                    s.Id,
                    Title = s.Title ?? s.FileName,
                    s.Artist,
                    s.TrackNumber,
                    s.DiscNumber,
                    DurationMs = s.DurationMs ?? s.DurationSeconds * 1000,
                    s.Extension,
                    BitRate = s.Bitrate,
                    s.HasCoverArt,
                    HasSyncedLyrics = lyrics.HasSyncedLyrics,
                    HasPlainLyrics = lyrics.HasPlainLyrics,
                    IsInstrumental = lyrics.IsInstrumental,
                    HasVideo = video is not null,
                    VideoOffsetMs = video?.SyncOffsetMs,
                    VideoDurationSeconds = video?.DurationSeconds,
                    // The bars baked into the frame, which the page's backdrop crops (see VideoInfoDto).
                    VideoLetterbox = video?.LetterboxFraction,
                    VideoPillarbox = video?.PillarboxFraction,
                };
            }),
        });
    }

    internal static async Task<IResult> StreamSharedSong(
        string token,
        int id,
        string? format,
        MusicHoarderDbContext db,
        IPcmDecoder decoder,
        CancellationToken ct,
        int? bitrate = null,
        bool? skipSmaller = null,
        ITranscodeCacheService? transcodeCache = null)
    {
        var paths = await ResolveSongInScopeAsync(db, token, id, ProjectStreamPaths, ct);
        return paths is null
            ? ShareNotFound()
            : await SongsEndpoints.StreamSongFileAsync(
                paths.DestinationPath,
                paths.SourcePath,
                format,
                decoder,
                ct,
                decodePool: DecodePool.Share,
                bitrate: bitrate,
                sourceExtension: paths.Extension,
                sourceBitrate: paths.Bitrate,
                skipSmaller: skipSmaller ?? true,
                transcodeCache: transcodeCache);
    }

    internal static async Task<IResult> GetSharedSongCover(
        string token,
        int id,
        MusicHoarderDbContext db,
        ICoverArtResolver coverArtResolver,
        ICoverThumbnailService thumbnails,
        ICoverResolutionCache coverCache,
        HttpContext http,
        int? size,
        CancellationToken ct)
    {
        var song = await ResolveSongMediaInScopeAsync(db, token, id, ct);
        if (song is null || song.IsSynthetic)
            return ShareNotFound();

        var version = CoverVersionStamp.ForMedia(song);
        const string thumbCacheControl = "private, max-age=604800";
        const string fullCacheControl = "private, max-age=86400";

        var cached = await SongsEndpoints.TryServeCachedCoverAsync(
            song, version, thumbnails, coverCache, http, size,
            thumbCacheControl, fullCacheControl, allowVideoThumbnail: false);
        if (cached is not null)
            return cached;

        return await SongsEndpoints.ServeCoverAsync(
            song, coverArtResolver, thumbnails, coverCache, http, size,
            resolveMusicVideoThumbnail: null,
            thumbCacheControl: thumbCacheControl,
            fullCacheControl: fullCacheControl,
            version: version);
    }

    internal static async Task<IResult> GetSharedSongLyrics(string token, int id, MusicHoarderDbContext db, CancellationToken ct)
    {
        var song = await ResolveSongInScopeAsync(db, token, id, ProjectLyrics, ct);
        if (song is null)
            return ShareNotFound();

        // Display* (not Effective*): the share page shows what the in-app viewer shows, including
        // the fall-back to an AI transcription when LRCLIB found nothing — without changing what
        // the library builder embeds into files.
        //
        // Pronunciation/translation ride along only while FRESH: a stale doc was generated from
        // different lyrics, so stacking it under the current lines would misalign for anonymous
        // viewers who have no Regenerate button.
        var hasOfficialWords = !string.IsNullOrWhiteSpace(song.SyncedLyrics) || !string.IsNullOrWhiteSpace(song.PlainLyrics);
        var hasTranscribedWords = !string.IsNullOrWhiteSpace(song.TranscribedSyncedLyrics) || !string.IsNullOrWhiteSpace(song.TranscribedPlainLyrics);
        var useTranscribed = SongMetadata.ComputeUseTranscribedForDisplay(
            song.LyricsStatus,
            hasTranscribedWords,
            song.PreferredLyricsSource,
            hasOfficialWords);

        var displaySynced = useTranscribed ? song.TranscribedSyncedLyrics : song.SyncedLyrics;
        var displayPlain = useTranscribed ? song.TranscribedPlainLyrics : song.PlainLyrics;
        var showsAsInstrumental = SongMetadata.ComputeShowsAsInstrumental(
            song.LyricsStatus,
            song.IsInstrumental,
            hasDisplayWords: !string.IsNullOrWhiteSpace(displaySynced) || !string.IsNullOrWhiteSpace(displayPlain));
        var provenance = SongMetadata.ComputeLyricsProvenance(
            useTranscribed,
            song.TranscriptionAlignedToReference,
            !string.IsNullOrWhiteSpace(song.SyncedLyrics),
            song.LyricsSyncOffsetMs);
        var currentLyricsForTranslation = !string.IsNullOrWhiteSpace(displaySynced) ? displaySynced : displayPlain;
        var isTranslationStale = song.LyricsTranslationStatus == LyricsTranslationStatus.Completed
            && song.LyricsTranslationSourceHash is not null
            && SongMetadata.ComputeLyricsFingerprint(currentLyricsForTranslation) != song.LyricsTranslationSourceHash;
        var translationFresh =
            song.LyricsTranslationStatus == LyricsTranslationStatus.Completed
            && !isTranslationStale
            // No words are shown for an instrumental, so neither is a translation of them.
            && !showsAsInstrumental;
        return Results.Ok(new
        {
            song.Id,
            Synced = displaySynced,
            Plain = displayPlain,
            // The AI disclosure travels with the lyrics onto the public share page — anyone reading these
            // words is entitled to know a machine wrote or re-timed them, signed in or not.
            LyricsProvenance = provenance.ToString(),
            IsInstrumental = showsAsInstrumental,
            RomanizedSynced = translationFresh ? song.RomanizedSyncedLyrics : null,
            RomanizedPlain = translationFresh ? song.RomanizedPlainLyrics : null,
            TranslatedSynced = translationFresh ? song.TranslatedSyncedLyrics : null,
            TranslatedPlain = translationFresh ? song.TranslatedPlainLyrics : null,
            DetectedLanguage = translationFresh ? song.DetectedLyricsLanguage : null,
        });
    }

    internal static async Task<IResult> StreamSharedSongVideo(string token, int id, MusicHoarderDbContext db, CancellationToken ct)
    {
        var share = await ResolveShareAsync(db, token, ct);
        if (share is null || !await IsSongInScopeAsync(db, share, id, ct))
            return ShareNotFound();

        var video = await db.SongMusicVideos.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(v => v.SongId == id && v.PurgedAtUtc == null, ct);
        return await MusicVideoEndpoints.StreamVideoFileAsync(video, ct);
    }

    // ── Beacons ─────────────────────────────────────────────────────────────────────────────

    /// <param name="Referrer">The share page's <c>document.referrer</c>, when it came from another site.</param>
    public sealed record ShareVisitRequest(string? Referrer);

    /// <summary>
    /// The share page reports its own open. A beacon rather than a count in <see cref="GetSharePayload"/>
    /// because the payload is also fetched by link-preview crawlers (the page renders server-side for
    /// its og-tags), and a crawler runs no script. 204 whether or not the visit was counted, so the
    /// response says nothing about the owner, the de-duplication or the cap.
    /// </summary>
    internal static async Task<IResult> RecordShareVisit(
        string token,
        ShareVisitRequest? body,
        HttpContext http,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ShareVisitTracker tracker,
        ChatService chat,
        ILogger<ChatService> logger,
        CancellationToken ct)
    {
        var share = await ResolveShareAsync(db, token, ct);
        if (share is null)
            return ShareNotFound();

        var visitor = ShareVisitor.From(http, currentUser.User, body?.Referrer);
        await tracker.TryRecordAsync(db, share, ShareVisitKind.View, songId: null, visitor, ct);

        // Opened by someone signed in to this instance: file it in their chat with the owner, the way
        // Spotify, TikTok and YouTube do. Best effort — the beacon's answer never depends on it — and
        // only for the visitor: the owner is not told who opened the link (see RecordShareOpenedAsync).
        if (share.Scope != ShareScope.Playlist
            && currentUser.User is { IsDemo: false } signedIn
            && signedIn.Id != share.OwnerUserId)
        {
            try
            {
                await chat.RecordShareOpenedAsync(share, signedIn.Id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not put share {ShareId} in the visitor's chats", share.Id);
            }
        }
        return Results.NoContent();
    }

    /// <summary>A shared track started playing. Only tracks the share covers are counted.</summary>
    internal static async Task<IResult> RecordSharePlay(
        string token,
        int id,
        HttpContext http,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ShareVisitTracker tracker,
        CancellationToken ct)
    {
        var share = await ResolveShareAsync(db, token, ct);
        if (share is null)
            return ShareNotFound();
        if (!await IsSongInScopeAsync(db, share, id, ct))
            return ShareNotFound();

        var visitor = ShareVisitor.From(http, currentUser.User, referrer: null);
        await tracker.TryRecordAsync(db, share, ShareVisitKind.Play, id, visitor, ct);
        return Results.NoContent();
    }

    /// <summary>Uniform 404 for unknown, revoked, and out-of-scope requests — no oracle for probing.</summary>
    private static IResult ShareNotFound() =>
        Results.NotFound(new { message = "This share link does not exist or has been revoked." });

    private static async Task<SongShare?> ResolveShareAsync(MusicHoarderDbContext db, string token, CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        var share = await db.SongShares.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(s => s.Token == token
                && s.RevokedAtUtc == null
                && (s.ExpiresAtUtc == null || s.ExpiresAtUtc > nowUtc), ct);
        if (share is null)
            return null;

        if (share.Scope == ShareScope.Playlist)
        {
            if (share.PlaylistId is not { } playlistId)
                return null;
            var exists = await db.Playlists.IgnoreQueryFilters().AsNoTracking()
                .AnyAsync(p => p.Id == playlistId && p.OwnerUserId == share.OwnerUserId, ct);
            if (!exists)
                return null;
        }

        return share;
    }

    private static async Task<(string Title, IReadOnlyList<int> SongIds)?> ResolvePlaylistAsync(
        MusicHoarderDbContext db,
        SongShare share,
        CancellationToken ct)
    {
        if (share.PlaylistId is not { } playlistId)
            return null;

        var playlist = await db.Playlists.IgnoreQueryFilters().AsNoTracking()
            .Include(p => p.Entries)
            .FirstOrDefaultAsync(p => p.Id == playlistId && p.OwnerUserId == share.OwnerUserId, ct);
        if (playlist is null)
            return null;

        var sources = new Dictionary<int, WishlistSource>();
        WishlistSource? source = null;
        if (playlist.WishlistSourceId is { } sourceId)
        {
            source = await db.WishlistSources.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == sourceId && s.OwnerUserId == share.OwnerUserId, ct);
            if (source is not null)
                sources[source.Id] = source;
        }

        var refsByPlaylist = await PlaylistTracks.LoadRefsAsync(db, [playlist], sources, ct);
        var refs = refsByPlaylist.GetValueOrDefault(playlist.Id) ?? [];
        var candidates = refs.Where(r => r.SongId != null).Select(r => r.SongId!.Value).ToList();
        var playable = await PlaylistTracks.PlayableForOwnerAsync(db, share.OwnerUserId, candidates, ct);
        var resolved = PlaylistTracks.Resolve(refs, playable);
        var title = source is not null && !string.IsNullOrWhiteSpace(source.Name) ? source.Name : playlist.Name;
        return (title, resolved.SongIds);
    }

    private static async Task<List<ProjectedShareTrack>> LoadOrderedTracksAsync(
        MusicHoarderDbContext db,
        Guid ownerUserId,
        IReadOnlyList<int> orderedSongIds,
        CancellationToken ct)
    {
        if (orderedSongIds.Count == 0)
            return [];

        var byId = await ProjectTracklist(
                db.Songs.IgnoreQueryFilters().AsNoTracking()
                    .Where(s => s.OwnerUserId == ownerUserId && s.DeletedAtUtc == null && orderedSongIds.Contains(s.Id)))
            .ToDictionaryAsync(s => s.Id, ct);

        var ordered = new List<ProjectedShareTrack>(orderedSongIds.Count);
        foreach (var id in orderedSongIds)
        {
            if (byId.TryGetValue(id, out var track))
                ordered.Add(track);
        }
        return ordered;
    }

    /// <summary>
    /// Every song the share's token may touch, projected to tracklist columns in tracklist order.
    /// Song scope is just the shared row; Album scope is the owner's tracks carrying the same
    /// (album-artist, album) tags — the same grouping the album pages use; Playlist scope is the
    /// live owner-owned tracks of the shared playlist in playlist order. Year is deliberately not
    /// matched for albums: per-track enrichment can leave one album's tracks with inconsistent years.
    /// </summary>
    private static async Task<List<ProjectedShareTrack>> LoadTracklistInScopeAsync(
        MusicHoarderDbContext db,
        SongShare share,
        CancellationToken ct)
    {
        if (share.Scope == ShareScope.Playlist)
        {
            var resolved = await ResolvePlaylistAsync(db, share, ct);
            return resolved is null ? [] : await LoadOrderedTracksAsync(db, share.OwnerUserId, resolved.Value.SongIds, ct);
        }

        if (share.SongId is not { } sharedSongId)
            return [];

        var shared = await ProjectTracklist(
                db.Songs.IgnoreQueryFilters().AsNoTracking()
                    .Where(s => s.Id == sharedSongId && s.OwnerUserId == share.OwnerUserId && s.DeletedAtUtc == null))
            .FirstOrDefaultAsync(ct);
        if (shared is null)
            return [];

        if (share.Scope == ShareScope.Song || string.IsNullOrWhiteSpace(shared.Album))
            return [shared];

        var albumLower = shared.Album!.ToLower();
        var artistLower = ((shared.AlbumArtist ?? shared.Artist) ?? "").ToLower();

        var tracks = await ProjectTracklist(WhereInAlbumShare(db, share.OwnerUserId, albumLower, artistLower))
            .ToListAsync(ct);

        // The shared song must stay reachable even if it is itself flagged a duplicate.
        if (tracks.All(s => s.Id != shared.Id))
            tracks.Add(shared);

        return tracks
            .OrderBy(s => s.DiscNumber ?? 1)
            .ThenBy(s => s.TrackNumber ?? int.MaxValue)
            .ThenBy(s => s.Title)
            .ToList();
    }

    internal static IQueryable<SongMetadata> WhereInAlbumShare(
        MusicHoarderDbContext db,
        Guid ownerUserId,
        string albumLower,
        string artistLower)
    {
        var albumKey = TitleNormalizer.NormalizeForSearch(albumLower);
        var artistKey = TitleNormalizer.NormalizeForSearch(artistLower);
        return db.Songs.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.OwnerUserId == ownerUserId
                && s.DeletedAtUtc == null
                && !s.IsDuplicate
                && s.NormalizedAlbumKey == albumKey
                && s.NormalizedArtistKey == artistKey
                && s.Album != null && s.Album.ToLower() == albumLower
                && ((s.AlbumArtist ?? s.Artist) ?? "").ToLower() == artistLower);
    }

    private static Task<AnchorScope?> LoadAnchorScopeAsync(
        MusicHoarderDbContext db,
        SongShare share,
        CancellationToken ct) =>
        share.SongId is not { } sharedSongId
            ? Task.FromResult<AnchorScope?>(null)
            : db.Songs.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.Id == sharedSongId && s.OwnerUserId == share.OwnerUserId && s.DeletedAtUtc == null)
                .Select(s => new AnchorScope(s.Album, s.AlbumArtist, s.Artist))
                .FirstOrDefaultAsync(ct);

    /// <summary>
    /// Fast point lookup for single-song share endpoints: 1-2 primary-key projections instead of
    /// loading the entire album and all 148 columns of <see cref="SongMetadata"/>.
    /// </summary>
    private static async Task<TResult?> ResolveSongInScopeAsync<TResult>(
        MusicHoarderDbContext db,
        string token,
        int songId,
        Func<IQueryable<SongMetadata>, IQueryable<TResult>> project,
        CancellationToken ct)
    {
        var share = await ResolveShareAsync(db, token, ct);
        if (share is null)
            return default;

        if (share.Scope == ShareScope.Playlist)
        {
            var resolved = await ResolvePlaylistAsync(db, share, ct);
            if (resolved is null || !resolved.Value.SongIds.Contains(songId))
                return default;
            return await project(
                    db.Songs.IgnoreQueryFilters().AsNoTracking()
                        .Where(s => s.Id == songId && s.OwnerUserId == share.OwnerUserId && s.DeletedAtUtc == null))
                .FirstOrDefaultAsync(ct);
        }

        // Check the shared anchor first so it stays reachable even when flagged IsDuplicate,
        // without needing a second query or album-key columns.
        if (share.SongId is { } sharedSongId && songId == sharedSongId)
        {
            return await project(
                    db.Songs.IgnoreQueryFilters().AsNoTracking()
                        .Where(s => s.Id == sharedSongId && s.OwnerUserId == share.OwnerUserId && s.DeletedAtUtc == null))
                .FirstOrDefaultAsync(ct);
        }

        if (share.Scope == ShareScope.Song)
            return default;

        var anchor = await LoadAnchorScopeAsync(db, share, ct);
        if (anchor is null || string.IsNullOrWhiteSpace(anchor.Album))
            return default;

        var albumLower = anchor.Album.ToLower();
        var artistLower = ((anchor.AlbumArtist ?? anchor.Artist) ?? "").ToLower();

        return await project(
                WhereInAlbumShare(db, share.OwnerUserId, albumLower, artistLower)
                    .Where(s => s.Id == songId))
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Lightweight membership check for handlers that only need to verify <paramref name="songId"/>
    /// is covered by <paramref name="share"/> without materializing any <see cref="SongMetadata"/> columns.
    /// </summary>
    private static async Task<bool> IsSongInScopeAsync(
        MusicHoarderDbContext db,
        SongShare share,
        int songId,
        CancellationToken ct)
    {
        if (share.Scope == ShareScope.Playlist)
        {
            var resolved = await ResolvePlaylistAsync(db, share, ct);
            return resolved is not null && resolved.Value.SongIds.Contains(songId);
        }

        if (share.SongId is { } sharedSongId && songId == sharedSongId)
        {
            return await db.Songs.IgnoreQueryFilters().AsNoTracking()
                .AnyAsync(s => s.Id == sharedSongId && s.OwnerUserId == share.OwnerUserId && s.DeletedAtUtc == null, ct);
        }

        if (share.Scope == ShareScope.Song)
            return false;

        var anchor = await LoadAnchorScopeAsync(db, share, ct);
        if (anchor is null || string.IsNullOrWhiteSpace(anchor.Album))
            return false;

        var albumLower = anchor.Album.ToLower();
        var artistLower = ((anchor.AlbumArtist ?? anchor.Artist) ?? "").ToLower();

        return await WhereInAlbumShare(db, share.OwnerUserId, albumLower, artistLower)
            .AnyAsync(s => s.Id == songId, ct);
    }

    internal static IQueryable<ProjectedShareTrack> ProjectTracklist(IQueryable<SongMetadata> query) =>
        SharedLyricsProjection.ProjectWithLyrics(query, (s, lyrics) => new ProjectedShareTrack
        {
            Id = s.Id,
            Title = s.Title,
            FileName = s.FileName,
            Artist = s.Artist,
            AlbumArtist = s.AlbumArtist,
            Album = s.Album,
            Year = s.Year,
            TrackNumber = s.TrackNumber,
            DiscNumber = s.DiscNumber,
            DurationMs = s.DurationMs,
            DurationSeconds = s.DurationSeconds,
            Extension = s.Extension,
            Bitrate = s.Bitrate,
            HasCoverArt = s.HasCoverArt,
            Lyrics = lyrics,
        });

    internal static IQueryable<ProjectedShareStreamPaths> ProjectStreamPaths(IQueryable<SongMetadata> query) =>
        query.Select(s => new ProjectedShareStreamPaths(s.DestinationPath, s.SourcePath, s.Extension, s.Bitrate));

    internal static IQueryable<ProjectedShareLyrics> ProjectLyrics(IQueryable<SongMetadata> query) =>
        query.Select(s => new ProjectedShareLyrics
        {
            Id = s.Id,
            LyricsStatus = s.LyricsStatus,
            IsInstrumental = s.IsInstrumental,
            PreferredLyricsSource = s.PreferredLyricsSource,
            SyncedLyrics = s.SyncedLyrics,
            PlainLyrics = s.PlainLyrics,
            TranscribedSyncedLyrics = s.TranscribedSyncedLyrics,
            TranscribedPlainLyrics = s.TranscribedPlainLyrics,
            TranscriptionAlignedToReference = s.TranscriptionAlignedToReference,
            LyricsSyncOffsetMs = s.LyricsSyncOffsetMs,
            LyricsTranslationStatus = s.LyricsTranslationStatus,
            LyricsTranslationSourceHash = s.LyricsTranslationSourceHash,
            RomanizedSyncedLyrics = s.RomanizedSyncedLyrics,
            RomanizedPlainLyrics = s.RomanizedPlainLyrics,
            TranslatedSyncedLyrics = s.TranslatedSyncedLyrics,
            TranslatedPlainLyrics = s.TranslatedPlainLyrics,
            DetectedLyricsLanguage = s.DetectedLyricsLanguage,
        });

    private sealed record AnchorScope(string? Album, string? AlbumArtist, string? Artist);

    internal sealed record ProjectedShareTrack
    {
        public required int Id { get; init; }
        public string? Title { get; init; }
        public required string FileName { get; init; }
        public string? Artist { get; init; }
        public string? AlbumArtist { get; init; }
        public string? Album { get; init; }
        public int? Year { get; init; }
        public int? TrackNumber { get; init; }
        public int? DiscNumber { get; init; }
        public int? DurationMs { get; init; }
        public int? DurationSeconds { get; init; }
        public required string Extension { get; init; }
        public int? Bitrate { get; init; }
        public bool HasCoverArt { get; init; }
        public required ProjectedLyricsPresence Lyrics { get; init; }
    }

    internal sealed record ProjectedShareStreamPaths(
        string? DestinationPath,
        string? SourcePath,
        string? Extension = null,
        int? Bitrate = null);

    internal sealed record ProjectedShareLyrics
    {
        public required int Id { get; init; }
        public LyricsStatus LyricsStatus { get; init; }
        public bool? IsInstrumental { get; init; }
        public PreferredLyricsSource PreferredLyricsSource { get; init; }
        public string? SyncedLyrics { get; init; }
        public string? PlainLyrics { get; init; }
        public string? TranscribedSyncedLyrics { get; init; }
        public string? TranscribedPlainLyrics { get; init; }
        public bool TranscriptionAlignedToReference { get; init; }
        public int? LyricsSyncOffsetMs { get; init; }
        public LyricsTranslationStatus LyricsTranslationStatus { get; init; }
        public string? LyricsTranslationSourceHash { get; init; }
        public string? RomanizedSyncedLyrics { get; init; }
        public string? RomanizedPlainLyrics { get; init; }
        public string? TranslatedSyncedLyrics { get; init; }
        public string? TranslatedPlainLyrics { get; init; }
        public string? DetectedLyricsLanguage { get; init; }
    }

    /// <summary>
    /// Fast point lookup for cover requests on a share link: 1-2 primary-key projections instead of
    /// scanning the entire owner's library and loading 100+ columns. Shares
    /// <see cref="WhereInAlbumShare"/> with <see cref="LoadTracklistInScopeAsync"/> so SQL case-folding
    /// membership rules can never diverge between tracklist, stream, and cover.
    /// </summary>
    internal static async Task<SongMediaRef?> ResolveSongMediaInScopeAsync(
        MusicHoarderDbContext db,
        string token,
        int songId,
        CancellationToken ct)
    {
        var share = await ResolveShareAsync(db, token, ct);
        if (share is null)
            return null;

        if (share.Scope == ShareScope.Playlist)
        {
            var resolved = await ResolvePlaylistAsync(db, share, ct);
            if (resolved is null || !resolved.Value.SongIds.Contains(songId))
                return null;
            return await db.Songs.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.Id == songId && s.OwnerUserId == share.OwnerUserId && s.DeletedAtUtc == null)
                .Select(s => new SongMediaRef(
                    s.Id, s.IsSynthetic, s.SourcePath, s.DestinationPath,
                    s.LastModifiedUtc, s.LibraryBuiltAtUtc, s.HasCoverArt, s.CoverUpdatedAtUtc))
                .FirstOrDefaultAsync(ct);
        }

        if (share.SongId is not { } sharedSongId)
            return null;

        var shared = await db.Songs.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.Id == sharedSongId && s.OwnerUserId == share.OwnerUserId && s.DeletedAtUtc == null)
            .Select(s => new
            {
                s.Id, s.IsSynthetic, s.SourcePath, s.DestinationPath, s.Album, s.AlbumArtist, s.Artist,
                s.LastModifiedUtc, s.LibraryBuiltAtUtc, s.HasCoverArt, s.CoverUpdatedAtUtc,
            })
            .FirstOrDefaultAsync(ct);
        if (shared is null)
            return null;

        if (songId == shared.Id)
            return new SongMediaRef(
                shared.Id, shared.IsSynthetic, shared.SourcePath, shared.DestinationPath,
                shared.LastModifiedUtc, shared.LibraryBuiltAtUtc, shared.HasCoverArt, shared.CoverUpdatedAtUtc);

        if (share.Scope == ShareScope.Song || string.IsNullOrWhiteSpace(shared.Album))
            return null;

        var albumLower = shared.Album.ToLower();
        var artistLower = ((shared.AlbumArtist ?? shared.Artist) ?? "").ToLower();

        return await WhereInAlbumShare(db, share.OwnerUserId, albumLower, artistLower)
            .Where(s => s.Id == songId)
            .Select(s => new SongMediaRef(
                s.Id, s.IsSynthetic, s.SourcePath, s.DestinationPath,
                s.LastModifiedUtc, s.LibraryBuiltAtUtc, s.HasCoverArt, s.CoverUpdatedAtUtc))
            .FirstOrDefaultAsync(ct);
    }
}
