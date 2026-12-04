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

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// Find a song, hear it, queue it: Deezer search, its 30-second clip, and a full-song audition
/// through YouTube. The audio is served from here because the page may only load media from its own
/// origin. The search and the clip are for any account that may download, like the import they
/// feed. The full-song audition runs yt-dlp on the instance's YouTube session for something nobody
/// asked to keep, so it stays the admin's.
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
            .RequireCapability(Capability.DownloadMusic);

        group.MapGet("/albums/{deezerId}", GetAlbum)
            .WithName("CatalogAlbum")
            .WithSummary("A Deezer album with its whole tracklist, marking tracks already on the wishlist.")
            .RequireAdmin();

        group.MapGet("/artists/{deezerId}", GetArtist)
            .WithName("CatalogArtist")
            .WithSummary("A Deezer artist with top tracks and a folded discography.")
            .RequireAdmin();

        group.MapGet("/preview/{deezerId}", Preview)
            .WithName("CatalogPreview")
            .WithSummary("A track's 30-second Deezer clip as audio/mpeg.")
            .RequireCapability(Capability.DownloadMusic);

        group.MapGet("/full/{deezerId}/resolve", ResolveFull)
            .WithName("CatalogFullResolve")
            .WithSummary("Find the YouTube audio for a track and warm the cache the stream route reads.")
            .RequireAdmin();

        group.MapGet("/full/{deezerId}", StreamFull)
            .WithName("CatalogFullStream")
            .WithSummary("The full song, proxied from YouTube with range support.")
            .RequireAdmin();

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
        if (await DeezerGate(providerRegistry, "Deezer catalog search is switched off in Settings.", ct) is { } gated)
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
        var statusById = await WishlistStatuses(db, tracks.Select(t => t.Id), ct);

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
            tracks.Select(t => CatalogTrack.From(t, statusById.GetValueOrDefault(t.Id))).ToList()));
    }

    internal static async Task<IResult> GetAlbum(
        string deezerId,
        IDeezerCatalogService deezer,
        MusicHoarderDbContext db,
        ILogger<CatalogTrack> logger,
        CancellationToken ct,
        IProviderRegistry? providerRegistry = null)
    {
        if (await DeezerGate(providerRegistry, "Deezer catalog browsing is switched off in Settings.", ct) is { } gated)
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
        var statusById = await WishlistStatuses(db, items.Select(t => t.Id!), ct);

        return Results.Ok(new CatalogAlbum(
            album.Id,
            album.Title,
            album.Artist ?? "",
            album.ArtistId,
            IsoDate(album.ReleaseDate),
            album.CoverUrl,
            ArtistDiscography.WireKind(ArtistDiscography.KindOf(album.RecordType)),
            album.Explicit,
            items.Select(t => CatalogTrack.From(t, album, statusById.GetValueOrDefault(t.Id!))).ToList()));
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
        if (await DeezerGate(providerRegistry, "Deezer catalog browsing is switched off in Settings.", ct) is { } gated)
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

        var statusById = await WishlistStatuses(db, top.Select(t => t.Id), ct);
        return Results.Ok(new CatalogArtist(
            deezerId,
            artist.Name,
            artist.PictureUrlLarge ?? artist.PictureUrl,
            artist.Fans,
            artist.AlbumCount,
            top.Select(t => CatalogTrack.From(t, statusById.GetValueOrDefault(t.Id))).ToList(),
            releases,
            ReleasesUnavailable: listing is null));
    }

    /// <summary>Null when Deezer could not be reached or rate limited, so a caller can degrade that part alone.</summary>
    private static async Task<T?> TryRead<T>(Func<Task<T?>> read, string what, string subject, ILogger logger, CancellationToken ct)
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
    private static async Task<Dictionary<string, string>> WishlistStatuses(
        MusicHoarderDbContext db, IEnumerable<string> deezerIds, CancellationToken ct)
    {
        var ids = deezerIds.Distinct(StringComparer.Ordinal).ToList();
        var rows = await db.WishlistItems.AsNoTracking()
            .Where(w => w.DeezerTrackId != null && ids.Contains(w.DeezerTrackId))
            .Select(w => new { w.DeezerTrackId, w.Status, w.UpdatedAtUtc })
            .ToListAsync(ct);
        return rows
            .GroupBy(r => r.DeezerTrackId!)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.UpdatedAtUtc).First().Status.ToString());
    }

    private static async Task<IResult?> DeezerGate(IProviderRegistry? providerRegistry, string message, CancellationToken ct) =>
        providerRegistry is not null && !await providerRegistry.IsEnabledAsync(ProviderModuleIds.CatalogDeezer, ct)
            ? Results.Json(new { error = "provider_disabled", message }, statusCode: StatusCodes.Status503ServiceUnavailable)
            : null;

    private static IResult Unavailable(string message) =>
        Results.Json(new { error = "catalog_unavailable", message }, statusCode: StatusCodes.Status502BadGateway);

    private static string? IsoDate(DateOnly? date) =>
        date?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    internal static async Task<IResult> Preview(
        string deezerId,
        HttpContext http,
        CatalogPreviewService previews,
        ILogger<CatalogPreviewService> logger,
        CancellationToken ct,
        IProviderRegistry? providerRegistry = null)
    {
        if (providerRegistry is not null
            && !await providerRegistry.IsEnabledAsync(ProviderModuleIds.CatalogDeezer, ct))
        {
            return Results.Json(
                new { error = "provider_disabled", message = "Deezer catalog previews are switched off in Settings." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (!CatalogIds.IsValid(deezerId))
            return InvalidId();

        byte[]? clip;
        try
        {
            clip = await previews.GetClipAsync(deezerId, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or ProviderRateLimitedException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not fetch the preview clip for {DeezerId}", LogSanitizer.ForLog(deezerId));
            return Results.Json(
                new { error = "catalog_unavailable", message = "The preview could not be loaded. Try again in a moment." },
                statusCode: StatusCodes.Status502BadGateway);
        }

        if (clip is null)
            return Results.NotFound(new { error = "no_preview" });

        http.Response.Headers.CacheControl = "private, max-age=1800";
        return Results.File(clip, "audio/mpeg", enableRangeProcessing: true);
    }

    internal static async Task<IResult> ResolveFull(
        string deezerId,
        ICatalogAudioResolver resolver,
        CancellationToken ct,
        IProviderRegistry? providerRegistry = null)
    {
        if (providerRegistry is not null
            && !await providerRegistry.IsEnabledAsync(ProviderModuleIds.CatalogYouTube, ct))
        {
            return Results.Json(
                new { error = "provider_disabled", message = "YouTube full-song audition is switched off in Settings." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (!CatalogIds.IsValid(deezerId))
            return InvalidId();

        try
        {
            var audio = await resolver.ResolveAsync(deezerId, ct);
            return Results.Ok(new FullTrackResolveResponse(audio.YouTubeVideoId, audio.VideoTitle, audio.DurationMs));
        }
        catch (CatalogResolveException ex)
        {
            return ResolveFailure(ex);
        }
    }

    internal static async Task<IResult> StreamFull(
        string deezerId,
        HttpContext context,
        ICatalogAudioResolver resolver,
        CatalogHttpClient audioHttp,
        ILogger<CatalogAudioResolver> logger,
        CancellationToken ct,
        IProviderRegistry? providerRegistry = null)
    {
        if (providerRegistry is not null
            && !await providerRegistry.IsEnabledAsync(ProviderModuleIds.CatalogYouTube, ct))
        {
            return Results.Json(
                new { error = "provider_disabled", message = "YouTube full-song audition is switched off in Settings." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return CatalogIds.IsValid(deezerId)
            ? await CatalogAudioProxy.StreamAsync(deezerId, context, resolver, audioHttp, logger, ct)
            : InvalidId();
    }

    internal static IResult ResolveFailure(CatalogResolveException ex) => ex.Kind switch
    {
        CatalogResolveFailure.NotFound =>
            Results.NotFound(new { error = "not_found", message = ex.Message }),
        CatalogResolveFailure.CatalogUnavailable =>
            Results.Json(new { error = "catalog_unavailable", message = ex.Message }, statusCode: StatusCodes.Status502BadGateway),
        CatalogResolveFailure.YtDlpMissing =>
            Results.Json(new { error = "youtube_unavailable", message = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable),
        _ =>
            Results.UnprocessableEntity(new { error = "youtube_failed", message = ex.Message }),
    };

    private static IResult InvalidId() =>
        Results.BadRequest(new { error = "invalid_id", message = "A Deezer id is digits only." });
}
