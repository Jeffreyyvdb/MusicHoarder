using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Artists;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Catalog;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Sharing;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// All music there is, whether the library has it or not: Deezer's search, albums and artists,
/// and the whole song through YouTube. The audio is served from here because the page
/// may only load media from its own origin. Listening is for every account but the shared demo; keeping a
/// song goes through the import, which asks for <see cref="Capability.DownloadMusic"/>.
/// </summary>
public static class CatalogEndpoints
{
    /// <summary>The search answers at most this many tracks, whatever Deezer offers.</summary>
    internal const int MaxSearchResults = 25;
    internal const int MaxArtistHits = 4;
    internal const int MaxAlbumHits = 8;
    internal const int MaxTopTracks = 10;
    internal const int MinQueryLength = 2;
    internal const int MaxQueryLength = 200;

    public static IEndpointRouteBuilder MapCatalogEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/catalog").WithTags("Catalog");

        group.MapGet("/search", Search)
            .WithName("CatalogSearch")
            .WithSummary("Search Deezer's catalog for artists, albums and tracks, marking tracks already on the wishlist.")
            .RequireNonDemo();

        group.MapGet("/albums/{deezerId}", GetAlbum)
            .WithName("CatalogAlbum")
            .WithSummary("A Deezer album with its whole tracklist, marking tracks already on the wishlist.")
            .RequireNonDemo();

        group.MapGet("/artists/{deezerId}", GetArtist)
            .WithName("CatalogArtist")
            .WithSummary("A Deezer artist with top tracks and a folded discography.")
            .RequireNonDemo();

        group.MapGet("/tracks/{deezerId}", GetTrack)
            .WithName("CatalogTrack")
            .WithSummary("One Deezer track with the caller's wishlist row for it, for a player that only kept its id.")
            .RequireNonDemo();

        group.MapGet("/tracks/{deezerId}/lyrics", GetLyrics)
            .WithName("CatalogLyrics")
            .WithSummary("Lyrics for a track the library may not have, from the enabled lyrics sources. Nothing is stored.")
            .RequireNonDemo();

        group.MapGet("/full/{deezerId}/resolve", ResolveFull)
            .WithName("CatalogFullResolve")
            .WithSummary("Find the YouTube audio for a track and warm the cache the stream route reads.")
            .RequireNonDemo();

        group.MapGet("/full/{deezerId}/warm", WarmFull)
            .WithName("CatalogFullWarm")
            .WithSummary("Start finding a track's audio ahead of a likely play. Answers at once; started is false when the server was too busy to.")
            .RequireNonDemo();

        group.MapGet("/full/{deezerId}", StreamFull)
            .WithName("CatalogFullStream")
            .WithSummary("The full song, proxied from YouTube with range support.")
            .RequireNonDemo();

        return app;
    }

    internal static async Task<IResult> Search(
        string? q,
        IDeezerCatalogService deezer,
        MusicHoarderDbContext db,
        ILogger<CatalogTrack> logger,
        CancellationToken ct,
        IProviderRegistry? providerRegistry = null)
    {
        if (await ProviderGate(providerRegistry, ProviderModuleIds.CatalogDeezer, "Deezer catalog search is switched off in Settings.", ct) is { } gated)
            return gated;

        var query = q?.Trim() ?? "";
        if (query.Length < MinQueryLength)
            return Results.Ok(new CatalogSearchResponse([], [], []));
        if (query.Length > MaxQueryLength)
            query = query[..MaxQueryLength];

        // The three searches are independent: only the track list is essential, so a failed artist or
        // album search shows as an empty list rather than taking the results down.
        var artistsTask = TryRead(() => deezer.SearchArtistsAsync(query, MaxArtistHits, ct), "artist search", query, logger, ct);
        var albumsTask = TryRead(() => deezer.SearchAlbumsAsync(query, MaxAlbumHits, ct), "album search", query, logger, ct);

        IReadOnlyList<DeezerCatalogTrack> hits;
        try
        {
            hits = await deezer.SearchTracksAsync(query, MaxSearchResults, ct);
        }
        catch (Exception ex) when (IsTransient(ex, ct))
        {
            logger.LogWarning(ex, "Deezer search failed for '{Query}'", LogSanitizer.ForLog(query));
            return Unavailable("Deezer could not be reached. Try again in a moment.");
        }

        var tracks = hits.Take(MaxSearchResults).ToList();
        var requestById = await RequestsFor(db, tracks.Select(t => t.Id), ct);

        var artists = ((await artistsTask) ?? [])
            .Where(a => a.Id is not null && !string.IsNullOrWhiteSpace(a.Name))
            .Take(MaxArtistHits)
            .Select(a => new CatalogArtistHit(a.Id!, a.Name!, a.PictureUrl, a.Fans, a.AlbumCount))
            .ToList();
        var albums = ((await albumsTask) ?? [])
            .Where(a => !string.IsNullOrWhiteSpace(a.Title))
            .Take(MaxAlbumHits)
            .Select(a => new CatalogAlbumHit(a.Id, a.Title!, a.ArtistName ?? "", a.ArtistId, a.CoverUrl,
                ArtistDiscography.WireKind(ArtistDiscography.KindOf(a.RecordType)), a.TrackCount, a.Explicit))
            .ToList();

        return Results.Ok(new CatalogSearchResponse(
            artists,
            albums,
            tracks.Select(t => CatalogTrack.From(t, requestById.GetValueOrDefault(t.Id))).ToList()));
    }

    internal static async Task<IResult> GetAlbum(
        string deezerId,
        IDeezerCatalogService deezer,
        MusicHoarderDbContext db,
        ILogger<CatalogTrack> logger,
        CancellationToken ct,
        IProviderRegistry? providerRegistry = null)
    {
        if (await ProviderGate(providerRegistry, ProviderModuleIds.CatalogDeezer, "Deezer catalog browsing is switched off in Settings.", ct) is { } gated)
            return gated;
        if (!CatalogIds.IsValid(deezerId))
            return InvalidId();

        DeezerAlbumDetail? album;
        try
        {
            album = await deezer.GetAlbumAsync(deezerId, ct);
        }
        catch (Exception ex) when (IsTransient(ex, ct))
        {
            logger.LogWarning(ex, "Deezer album {DeezerId} could not be read", LogSanitizer.ForLog(deezerId));
            return Unavailable("Deezer could not be reached. Try again in a moment.");
        }

        if (album is null || string.IsNullOrWhiteSpace(album.Title))
            return Results.NotFound(new { error = "not_found" });

        var items = album.Tracks
            .Where(t => !string.IsNullOrEmpty(t.Id))
            .OrderBy(t => t.DiscNumber)
            .ThenBy(t => t.TrackNumber)
            .ToList();
        var requestById = await RequestsFor(db, items.Select(t => t.Id!), ct);

        return Results.Ok(new CatalogAlbum(
            album.Id,
            album.Title,
            album.Artist ?? "",
            album.ArtistId,
            IsoDate(album.ReleaseDate),
            album.CoverUrl,
            ArtistDiscography.WireKind(ArtistDiscography.KindOf(album.RecordType)),
            album.Explicit,
            items.Select(t => CatalogTrack.From(t, album, requestById.GetValueOrDefault(t.Id!))).ToList()));
    }

    internal static async Task<IResult> GetArtist(
        string deezerId,
        IDeezerCatalogService deezer,
        MusicHoarderDbContext db,
        ILogger<CatalogTrack> logger,
        CancellationToken ct,
        IProviderRegistry? providerRegistry = null,
        TimeProvider? time = null)
    {
        if (await ProviderGate(providerRegistry, ProviderModuleIds.CatalogDeezer, "Deezer catalog browsing is switched off in Settings.", ct) is { } gated)
            return gated;
        if (!CatalogIds.IsValid(deezerId))
            return InvalidId();

        DeezerArtistCandidate? artist;
        try
        {
            artist = await deezer.GetArtistAsync(deezerId, ct);
        }
        catch (Exception ex) when (IsTransient(ex, ct))
        {
            logger.LogWarning(ex, "Deezer artist {DeezerId} could not be read", LogSanitizer.ForLog(deezerId));
            return Unavailable("Deezer could not be reached. Try again in a moment.");
        }

        if (artist is null || string.IsNullOrWhiteSpace(artist.Name))
            return Results.NotFound(new { error = "not_found" });

        // The two lists are independent of each other, and each degrades on its own.
        var topTask = TryRead(() => deezer.GetArtistTopTracksAsync(deezerId, MaxTopTracks, ct), "top tracks", deezerId, logger, ct);
        var releasesTask = TryRead(() => deezer.GetArtistReleasesAsync(deezerId, ct), "releases", deezerId, logger, ct);
        var top = ((await topTask) ?? []).Take(MaxTopTracks).ToList();
        var listing = await releasesTask;

        var today = DateOnly.FromDateTime((time ?? TimeProvider.System).GetUtcNow().UtcDateTime);
        var releases = (listing is null ? [] : ArtistDiscography.Group(listing))
            .Select(r => new CatalogRelease(r.PrimaryId, ArtistDiscography.WireKind(r.Kind), r.Title,
                IsoDate(r.ReleaseDate), r.CoverUrl, r.Explicit, r.ReleaseDate is { } d && d > today))
            .ToList();

        var requestById = await RequestsFor(db, top.Select(t => t.Id), ct);
        return Results.Ok(new CatalogArtist(
            deezerId,
            artist.Name,
            artist.PictureUrlLarge ?? artist.PictureUrl,
            artist.Fans,
            artist.AlbumCount,
            top.Select(t => CatalogTrack.From(t, requestById.GetValueOrDefault(t.Id))).ToList(),
            releases,
            ReleasesUnavailable: listing is null));
    }

    /// <summary>Null when Deezer could not be reached or rate limited, so a caller can degrade that part alone.</summary>
    private static async Task<T?> TryRead<T>(Func<Task<T>> read, string what, string subject, ILogger logger, CancellationToken ct)
    {
        try
        {
            return await read();
        }
        catch (Exception ex) when (IsTransient(ex, ct))
        {
            logger.LogWarning(ex, "Deezer {What} for '{Subject}' failed", what, LogSanitizer.ForLog(subject));
            return default;
        }
    }

    private static bool IsTransient(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException or TaskCanceledException or ProviderRateLimitedException && !ct.IsCancellationRequested;

    /// <summary>One query for the page: a track on the wishlist more than once shows its newest row.</summary>
    private static async Task<Dictionary<string, CatalogRequest>> RequestsFor(
        MusicHoarderDbContext db, IEnumerable<string> deezerIds, CancellationToken ct)
    {
        var ids = deezerIds.Distinct(StringComparer.Ordinal).ToList();
        var rows = await db.WishlistItems.AsNoTracking()
            .Where(w => w.DeezerTrackId != null && ids.Contains(w.DeezerTrackId))
            .Select(w => new
            {
                w.DeezerTrackId, w.Id, w.Status, w.UpdatedAtUtc,
                // A download that came to nothing brings no like: the heart is empty, and pressing it asks again.
                LikeWaits = w.LikeOnArrivalAtUtc != null && w.Status != WishlistItemStatus.NotFound
                    && (w.Status != WishlistItemStatus.Failed || w.NextAttemptAtUtc != null),
                SongId = w.DownloadedSong != null && w.DownloadedSong.DeletedAtUtc == null ? w.DownloadedSongId : null,
            })
            .ToListAsync(ct);
        return rows
            .GroupBy(r => r.DeezerTrackId!)
            .ToDictionary(g => g.Key, g =>
            {
                var newest = g.OrderByDescending(r => r.UpdatedAtUtc).First();
                return new CatalogRequest(newest.Id, newest.Status.ToString(), newest.LikeWaits, newest.SongId);
            });
    }

    private static async Task<IResult?> ProviderGate(
        IProviderRegistry? providerRegistry, string moduleId, string message, CancellationToken ct) =>
        providerRegistry is not null && !await providerRegistry.IsEnabledAsync(moduleId, ct)
            ? Results.Json(new { error = "provider_disabled", message }, statusCode: StatusCodes.Status503ServiceUnavailable)
            : null;

    private static IResult Unavailable(string message) =>
        Results.Json(new { error = "catalog_unavailable", message }, statusCode: StatusCodes.Status502BadGateway);

    private static string? IsoDate(DateOnly? date) =>
        date?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    internal static async Task<IResult> GetTrack(
        string deezerId,
        IDeezerCatalogService deezer,
        MusicHoarderDbContext db,
        ILogger<CatalogTrack> logger,
        CancellationToken ct,
        IProviderRegistry? providerRegistry = null)
    {
        if (await ProviderGate(providerRegistry, ProviderModuleIds.CatalogDeezer, "Deezer catalog browsing is switched off in Settings.", ct) is { } gated)
            return gated;
        if (!CatalogIds.IsValid(deezerId))
            return InvalidId();

        DeezerCatalogTrack? track;
        try
        {
            track = await deezer.LookupByIdAsync(deezerId, ct);
        }
        catch (Exception ex) when (IsTransient(ex, ct))
        {
            logger.LogWarning(ex, "Deezer track {DeezerId} could not be read", LogSanitizer.ForLog(deezerId));
            return Unavailable("Deezer could not be reached. Try again in a moment.");
        }
        if (track is null)
            return Results.NotFound(new { error = "not_found" });

        var requestById = await RequestsFor(db, [track.Id], ct);
        return Results.Ok(CatalogTrack.From(track, requestById.GetValueOrDefault(track.Id)));
    }

    internal static async Task<IResult> GetLyrics(
        string deezerId, CatalogLyrics lyrics, ILogger<CatalogTrack> logger, CancellationToken ct)
    {
        if (!CatalogIds.IsValid(deezerId))
            return InvalidId();
        try
        {
            return await lyrics.ForAsync(deezerId, ct) is { } found
                ? Results.Ok(found)
                : Results.NotFound(new { error = "not_found", message = "Deezer has no such track." });
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Lyrics for Deezer track {DeezerId} could not be read", LogSanitizer.ForLog(deezerId));
            return Unavailable("The lyrics could not be looked up. Try again in a moment.");
        }
    }

    internal static async Task<IResult> ResolveFull(
        string deezerId,
        ICatalogAudioResolver resolver,
        CancellationToken ct,
        IProviderRegistry? providerRegistry = null,
        ICurrentUserAccessor? currentUser = null)
    {
        if (await ProviderGate(providerRegistry, ProviderModuleIds.CatalogYouTube, "Playing songs from the catalog is switched off in Settings.", ct) is { } gated)
            return gated;

        if (!CatalogIds.IsValid(deezerId))
            return InvalidId();

        try
        {
            var audio = await resolver.ResolveAsync(deezerId, ct);
            return Results.Ok(new FullTrackResolveResponse(audio.YouTubeVideoId, audio.VideoTitle, audio.DurationMs));
        }
        catch (CatalogResolveException ex)
        {
            return ResolveFailure(ex, HostDetails.VisibleTo(currentUser?.User));
        }
    }

    internal static async Task<IResult> WarmFull(
        string deezerId,
        ICatalogAudioResolver resolver,
        CancellationToken ct,
        IProviderRegistry? providerRegistry = null)
    {
        if (await ProviderGate(providerRegistry, ProviderModuleIds.CatalogYouTube, "Playing songs from the catalog is switched off in Settings.", ct) is { } gated)
            return gated;
        if (!CatalogIds.IsValid(deezerId))
            return InvalidId();

        return Results.Ok(new { started = resolver.Warm(deezerId) });
    }

    internal static async Task<IResult> StreamFull(
        string deezerId,
        HttpContext context,
        ICatalogAudioResolver resolver,
        CatalogHttpClient audioHttp,
        ILogger<CatalogAudioResolver> logger,
        CancellationToken ct,
        IProviderRegistry? providerRegistry = null,
        ICurrentUserAccessor? currentUser = null)
    {
        if (await ProviderGate(providerRegistry, ProviderModuleIds.CatalogYouTube, "Playing songs from the catalog is switched off in Settings.", ct) is { } gated)
            return gated;

        return CatalogIds.IsValid(deezerId)
            ? await CatalogAudioProxy.StreamAsync(deezerId, context, resolver, audioHttp, logger, HostDetails.VisibleTo(currentUser?.User), ct)
            : InvalidId();
    }

    /// <summary>What yt-dlp wrote describes the server, so only a caller who may see the host gets it.</summary>
    internal static IResult ResolveFailure(CatalogResolveException ex, bool showHostDetails) => ex.Kind switch
    {
        CatalogResolveFailure.NotFound =>
            Results.NotFound(new { error = "not_found", message = ex.Message }),
        CatalogResolveFailure.CatalogUnavailable =>
            Results.Json(new { error = "catalog_unavailable", message = ex.Message }, statusCode: StatusCodes.Status502BadGateway),
        CatalogResolveFailure.YtDlpMissing =>
            Results.Json(new { error = "youtube_unavailable", message = showHostDetails ? ex.Message : "Songs from the catalog cannot be played on this server right now." }, statusCode: StatusCodes.Status503ServiceUnavailable),
        _ =>
            Results.UnprocessableEntity(new { error = "youtube_failed", message = showHostDetails ? ex.Message : "YouTube would not play this song. Try again in a moment." }),
    };

    private static IResult InvalidId() =>
        Results.BadRequest(new { error = "invalid_id", message = "A Deezer id is digits only." });
}
