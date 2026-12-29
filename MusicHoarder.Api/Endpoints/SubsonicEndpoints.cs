using System.Globalization;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Navidrome;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Scrobbling;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Subsonic;
using MusicHoarder.Api.Sync;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// Native OpenSubsonic / Subsonic 1.16.1 REST facade on <c>/rest/{method}</c> and
/// <c>/rest/{method}.view</c> (both GET and POST), plus authenticated account endpoints under
/// <c>/api/auth/subsonic-token</c> for managing per-user revocable app tokens.
/// </summary>
public static class SubsonicEndpoints
{
    private static readonly XNamespace Ns = SubsonicResponseWriter.XmlNs;

    public static IEndpointRouteBuilder MapSubsonicEndpoints(this IEndpointRouteBuilder app)
    {
        // Account endpoints for generating, inspecting metadata for, and revoking the caller's
        // per-user Subsonic app token. /api/auth/ is allowlisted in RequireAuthMiddleware, so each
        // handler explicitly checks currentUser.User and refuses anonymous callers with 401.
        var tokenGroup = app.MapGroup("/api/auth/subsonic-token")
            .WithTags("Auth")
            .AddEndpointFilter<RefuseCrossSitePostFilter>();

        tokenGroup.MapGet("", GetSubsonicTokenMetadata)
            .WithName("GetSubsonicTokenMetadata")
            .WithSummary("Returns metadata for the caller's Subsonic app token without revealing the secret.");

        tokenGroup.MapPost("", GenerateSubsonicToken)
            .WithName("GenerateSubsonicToken")
            .WithSummary("Generates or rotates the caller's revocable Subsonic app token and returns it once.");

        tokenGroup.MapDelete("", RevokeSubsonicToken)
            .WithName("RevokeSubsonicToken")
            .WithSummary("Revokes the caller's Subsonic app token immediately.");

        // Native OpenSubsonic / Subsonic 1.16.1 REST facade.
        // GET and POST are mapped as separate endpoints (never a single multi-verb endpoint) so
        // every route obeys AccessControlRouteInvariantTests' single-safety-class invariant.
        var restGroup = app.MapGroup("/rest")
            .WithTags("OpenSubsonic")
            .DisableAntiforgery()
            .AddEndpointFilter<SubsonicAuthEndpointFilter>();

        restGroup.MapGet("/{method}", HandleRestRequest)
            .WithName("OpenSubsonicGet");

        restGroup.MapPost("/{method}", HandleRestRequest)
            .WithName("OpenSubsonicPost");

        return app;
    }

    // -------------------------------------------------------------------------
    // Account token management (/api/auth/subsonic-token)
    // -------------------------------------------------------------------------

    internal static async Task<IResult> GetSubsonicTokenMetadata(
        ICurrentUserAccessor currentUser,
        ISubsonicTokenService tokenService,
        CancellationToken ct)
    {
        if (currentUser.User is not { } user)
            return Results.Json(new { error = "unauthenticated" }, statusCode: StatusCodes.Status401Unauthorized);

        var meta = await tokenService.GetMetadataAsync(user.Id, user.Email, ct);
        return Results.Ok(meta);
    }

    internal static async Task<IResult> GenerateSubsonicToken(
        ICurrentUserAccessor currentUser,
        ISubsonicTokenService tokenService,
        CancellationToken ct)
    {
        if (currentUser.User is not { } user)
            return Results.Json(new { error = "unauthenticated" }, statusCode: StatusCodes.Status401Unauthorized);
        if (user.IsDemo)
            return Results.Json(new { error = "demo_read_only" }, statusCode: StatusCodes.Status403Forbidden);

        var created = await tokenService.GenerateAsync(user.Id, user.Email, ct);
        return Results.Ok(created);
    }

    internal static async Task<IResult> RevokeSubsonicToken(
        ICurrentUserAccessor currentUser,
        ISubsonicTokenService tokenService,
        CancellationToken ct)
    {
        if (currentUser.User is not { } user)
            return Results.Json(new { error = "unauthenticated" }, statusCode: StatusCodes.Status401Unauthorized);
        if (user.IsDemo)
            return Results.Json(new { error = "demo_read_only" }, statusCode: StatusCodes.Status403Forbidden);

        var revoked = await tokenService.RevokeAsync(user.Id, ct);
        return Results.Ok(new { revoked });
    }

    // -------------------------------------------------------------------------
    // OpenSubsonic REST dispatcher (/rest/{method} & /rest/{method}.view)
    // -------------------------------------------------------------------------

    internal static async Task<IResult> HandleRestRequest(
        string method,
        HttpContext http,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ILibraryScopeResolver scopeResolver,
        SubsonicLibraryService libraryService,
        IOwnerLookupService ownerLookup,
        IOptionsMonitor<MusicEnricherOptions> enricherOptions,
        IPcmDecoder pcmDecoder,
        ITranscodeCacheService transcodeCache,
        ICoverArtResolver coverArtResolver,
        ICoverThumbnailService thumbnails,
        ICoverResolutionCache coverCache,
        IPlaylistCoverStore playlistCoverStore,
        ILibraryPlaylistExporter playlistExporter,
        LibraryPlaylistExportQueue playlistExportQueue,
        INavidromeLikeEnqueuer navidrome,
        ITrackSyncEnqueuer trackSync,
        ISpotifyLikeMirrorTrigger spotifyLikes,
        ScrobbleWakeSignal scrobbleSignal,
        CancellationToken ct)
    {
        var req = await SubsonicRequest.ParseAsync(http.Request, ct);
        var normalized = SubsonicAuthEndpointFilter.NormalizeMethodName(method);

        return normalized.ToLowerInvariant() switch
        {
            // System
            "ping" => HandlePing(req),
            "getlicense" => HandleGetLicense(req, currentUser),
            "getuser" => HandleGetUser(req, currentUser, enricherOptions.CurrentValue),
            "getopensubsonicextensions" => HandleGetOpenSubsonicExtensions(req),

            // Library browsing & search
            "getmusicfolders" => HandleGetMusicFolders(req),
            "getartists" => await HandleGetArtistsAsync(req, libraryService, ct),
            "getartist" => await HandleGetArtistAsync(req, libraryService, ct),
            "getalbumlist2" => await HandleGetAlbumList2Async(req, libraryService, ct),
            "getalbum" => await HandleGetAlbumAsync(req, libraryService, ct),
            "getsong" => await HandleGetSongAsync(req, libraryService, ct),
            "getgenres" => await HandleGetGenresAsync(req, libraryService, ct),
            "getrandomsongs" => await HandleGetRandomSongsAsync(req, libraryService, ct),
            "getsongsbygenre" => await HandleGetSongsByGenreAsync(req, libraryService, ct),
            "search3" => await HandleSearch3Async(req, libraryService, ct),

            // Media
            "stream" => await HandleStreamAsync(req, db, scopeResolver, pcmDecoder, transcodeCache, ct),
            "download" => await HandleDownloadAsync(req, db, scopeResolver, enricherOptions, transcodeCache, ct),
            "getcoverart" => await HandleGetCoverArtAsync(
                req, http, db, scopeResolver, libraryService, coverArtResolver, thumbnails, coverCache, playlistCoverStore, ct),

            // Playlists
            "getplaylists" => await HandleGetPlaylistsAsync(req, db, currentUser, scopeResolver, libraryService, ct),
            "getplaylist" => await HandleGetPlaylistAsync(req, db, currentUser, scopeResolver, libraryService, ct),
            "createplaylist" => await HandleCreatePlaylistAsync(
                req, db, currentUser, scopeResolver, ownerLookup, playlistExportQueue, libraryService, ct),
            "updateplaylist" => await HandleUpdatePlaylistAsync(
                req, db, currentUser, scopeResolver, ownerLookup, playlistExportQueue, ct),
            "deleteplaylist" => await HandleDeletePlaylistAsync(
                req, db, currentUser, playlistExporter, playlistCoverStore, ct),

            // Interactions
            "star" => await HandleStarAsync(
                req, isStar: true, db, scopeResolver, currentUser, libraryService, navidrome, trackSync, spotifyLikes, ct),
            "unstar" => await HandleStarAsync(
                req, isStar: false, db, scopeResolver, currentUser, libraryService, navidrome, trackSync, spotifyLikes, ct),
            "getstarred2" => await HandleGetStarred2Async(req, libraryService, ct),
            "scrobble" => await HandleScrobbleAsync(req, db, scopeResolver, currentUser, scrobbleSignal, ct),

            _ => SubsonicResponseWriter.Error(req, SubsonicErrorCodes.Generic, $"Unsupported endpoint '{normalized}'."),
        };
    }

    // -------------------------------------------------------------------------
    // System endpoints
    // -------------------------------------------------------------------------

    private static IResult HandlePing(SubsonicRequest req) =>
        SubsonicResponseWriter.Ok(req);

    private static IResult HandleGetLicense(SubsonicRequest req, ICurrentUserAccessor currentUser)
    {
        var email = currentUser.User?.Email ?? "user@musichoarder.local";
        var json = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["valid"] = true,
            ["email"] = email,
            ["licenseExpires"] = "2099-12-31T23:59:59Z",
        };
        var xml = new XElement(
            Ns + "license",
            new XAttribute("valid", "true"),
            new XAttribute("email", email),
            new XAttribute("licenseExpires", "2099-12-31T23:59:59Z"));
        return SubsonicResponseWriter.Ok(req, "license", json, xml);
    }

    private static IResult HandleGetUser(SubsonicRequest req, ICurrentUserAccessor currentUser, MusicEnricherOptions options)
    {
        var user = currentUser.User!;
        var requested = req.Get("username");
        if (!string.IsNullOrWhiteSpace(requested)
            && !string.Equals(requested.Trim(), user.Email, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(requested.Trim(), user.DisplayName, StringComparison.OrdinalIgnoreCase)
            && !user.IsAdmin)
        {
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotAuthorized, "Not authorized to inspect another user.");
        }

        return SubsonicResponseWriter.Ok(
            req,
            "user",
            SubsonicSerializers.UserToJson(user, options.EnableDownloads),
            SubsonicSerializers.UserToXml(user, options.EnableDownloads));
    }

    private static IResult HandleGetOpenSubsonicExtensions(SubsonicRequest req)
    {
        var extensions = new (string Name, int[] Versions)[]
        {
            ("apiKeyAuthentication", [1]),
            ("formPost", [1]),
        };

        var json = extensions
            .Select(e => new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["name"] = e.Name,
                ["versions"] = e.Versions,
            })
            .ToList();

        var xml = extensions
            .Select(e => new XElement(
                Ns + "openSubsonicExtensions",
                new XAttribute("name", e.Name),
                e.Versions.Select(v => new XElement(Ns + "versions", v.ToString(CultureInfo.InvariantCulture)))))
            .ToList();

        return SubsonicResponseWriter.Ok(req, "openSubsonicExtensions", json, xml);
    }

    // -------------------------------------------------------------------------
    // Library browsing & search endpoints
    // -------------------------------------------------------------------------

    private static IResult HandleGetMusicFolders(SubsonicRequest req)
    {
        var json = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["musicFolder"] = new[]
            {
                new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["id"] = 1,
                    ["name"] = "Music",
                },
            },
        };
        var xml = new XElement(
            Ns + "musicFolders",
            new XElement(
                Ns + "musicFolder",
                new XAttribute("id", "1"),
                new XAttribute("name", "Music")));

        return SubsonicResponseWriter.Ok(req, "musicFolders", json, xml);
    }

    private static async Task<IResult> HandleGetArtistsAsync(
        SubsonicRequest req, SubsonicLibraryService libraryService, CancellationToken ct)
    {
        var snapshot = await libraryService.LoadAsync(ct);

        var grouped = snapshot.Artists
            .GroupBy(a => SubsonicSerializers.IndexBucketFor(a.Name), StringComparer.Ordinal)
            .OrderBy(g => g.Key == "#" ? 1 : 0)
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .ToList();

        var jsonIndices = grouped
            .Select(g => new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["name"] = g.Key,
                ["artist"] = g.Select(a => SubsonicSerializers.ArtistToJson(a, includeAlbums: false)).ToList(),
            })
            .ToList();

        var json = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["ignoredArticles"] = SubsonicSerializers.IgnoredArticles,
            ["index"] = jsonIndices,
        };

        var xml = new XElement(
            Ns + "artists",
            new XAttribute("ignoredArticles", SubsonicSerializers.IgnoredArticles),
            grouped.Select(g => new XElement(
                Ns + "index",
                new XAttribute("name", g.Key),
                g.Select(a => SubsonicSerializers.ArtistToXml(a, includeAlbums: false)))));

        return SubsonicResponseWriter.Ok(req, "artists", json, xml);
    }

    private static async Task<IResult> HandleGetArtistAsync(
        SubsonicRequest req, SubsonicLibraryService libraryService, CancellationToken ct)
    {
        var id = req.Get("id");
        if (string.IsNullOrWhiteSpace(id))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.MissingParameter, "Required parameter 'id' is missing.");

        var snapshot = await libraryService.LoadAsync(ct);
        if (!snapshot.ArtistsById.TryGetValue(id.Trim(), out var artist))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Artist not found.");

        return SubsonicResponseWriter.Ok(
            req,
            "artist",
            SubsonicSerializers.ArtistToJson(artist, includeAlbums: true),
            SubsonicSerializers.ArtistToXml(artist, includeAlbums: true));
    }

    private static async Task<IResult> HandleGetAlbumList2Async(
        SubsonicRequest req, SubsonicLibraryService libraryService, CancellationToken ct)
    {
        var type = req.Get("type")?.Trim();
        if (string.IsNullOrWhiteSpace(type))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.MissingParameter, "Required parameter 'type' is missing.");

        var size = Math.Clamp(req.GetInt("size") ?? 10, 1, 500);
        var offset = Math.Max(0, req.GetInt("offset") ?? 0);

        var snapshot = await libraryService.LoadAsync(ct);
        IEnumerable<SubsonicAlbumView> query = snapshot.Albums;

        switch (type.ToLowerInvariant())
        {
            case "random":
                query = query.OrderBy(_ => Random.Shared.Next());
                break;
            case "newest":
                query = query.OrderByDescending(a => a.CreatedAtUtc).ThenBy(a => a.Name, StringComparer.InvariantCultureIgnoreCase);
                break;
            case "frequent":
                query = query.Where(a => a.PlayCount > 0)
                    .OrderByDescending(a => a.PlayCount)
                    .ThenByDescending(a => a.LastPlayedAtUtc);
                break;
            case "recent":
                query = query.Where(a => a.LastPlayedAtUtc.HasValue)
                    .OrderByDescending(a => a.LastPlayedAtUtc);
                break;
            case "starred":
                query = query.Where(a => a.StarredAtUtc.HasValue)
                    .OrderByDescending(a => a.StarredAtUtc);
                break;
            case "alphabeticalbyname":
                query = query.OrderBy(a => a.Name, StringComparer.InvariantCultureIgnoreCase);
                break;
            case "alphabeticalbyartist":
                query = query.OrderBy(a => a.Artist, StringComparer.InvariantCultureIgnoreCase)
                    .ThenBy(a => a.Name, StringComparer.InvariantCultureIgnoreCase);
                break;
            case "byyear":
                var fromYear = req.GetInt("fromYear");
                var toYear = req.GetInt("toYear");
                if (fromYear is null || toYear is null)
                    return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.MissingParameter, "Required parameters 'fromYear' and 'toYear' are missing.");
                var descending = fromYear.Value > toYear.Value;
                var minY = Math.Min(fromYear.Value, toYear.Value);
                var maxY = Math.Max(fromYear.Value, toYear.Value);
                query = query.Where(a => a.Year.HasValue && a.Year.Value >= minY && a.Year.Value <= maxY);
                query = descending
                    ? query.OrderByDescending(a => a.Year).ThenBy(a => a.Name, StringComparer.InvariantCultureIgnoreCase)
                    : query.OrderBy(a => a.Year).ThenBy(a => a.Name, StringComparer.InvariantCultureIgnoreCase);
                break;
            case "bygenre":
                var genre = req.Get("genre")?.Trim();
                if (string.IsNullOrWhiteSpace(genre))
                    return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.MissingParameter, "Required parameter 'genre' is missing.");
                query = query.Where(a => a.Songs.Any(s =>
                    !string.IsNullOrWhiteSpace(s.Genre)
                    && string.Equals(s.Genre, genre, StringComparison.OrdinalIgnoreCase)));
                break;
            default:
                return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.Generic, $"Unsupported album list type '{type}'.");
        }

        var page = query.Skip(offset).Take(size).ToList();
        var json = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["album"] = page.Select(a => SubsonicSerializers.AlbumToJson(a, includeSongs: false)).ToList(),
        };
        var xml = new XElement(
            Ns + "albumList2",
            page.Select(a => SubsonicSerializers.AlbumToXml(a, includeSongs: false)));

        return SubsonicResponseWriter.Ok(req, "albumList2", json, xml);
    }

    private static async Task<IResult> HandleGetAlbumAsync(
        SubsonicRequest req, SubsonicLibraryService libraryService, CancellationToken ct)
    {
        var id = req.Get("id");
        if (string.IsNullOrWhiteSpace(id))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.MissingParameter, "Required parameter 'id' is missing.");

        var snapshot = await libraryService.LoadAsync(ct);
        if (!snapshot.AlbumsById.TryGetValue(id.Trim(), out var album))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Album not found.");

        return SubsonicResponseWriter.Ok(
            req,
            "album",
            SubsonicSerializers.AlbumToJson(album, includeSongs: true),
            SubsonicSerializers.AlbumToXml(album, includeSongs: true));
    }

    private static async Task<IResult> HandleGetSongAsync(
        SubsonicRequest req, SubsonicLibraryService libraryService, CancellationToken ct)
    {
        var id = req.Get("id");
        if (string.IsNullOrWhiteSpace(id))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.MissingParameter, "Required parameter 'id' is missing.");

        if (!SubsonicIds.TryParseSongId(id, out var songId))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Song not found.");

        var track = await libraryService.LoadTrackAsync(songId, ct);
        if (track is null)
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Song not found.");

        return SubsonicResponseWriter.Ok(
            req,
            "song",
            SubsonicSerializers.SongToJson(track),
            SubsonicSerializers.SongToXml(track, "song"));
    }

    private static async Task<IResult> HandleGetGenresAsync(
        SubsonicRequest req, SubsonicLibraryService libraryService, CancellationToken ct)
    {
        var snapshot = await libraryService.LoadAsync(ct);
        var buckets = new Dictionary<string, (string Name, int SongCount, HashSet<string> AlbumIds)>(StringComparer.OrdinalIgnoreCase);

        foreach (var track in snapshot.Tracks)
        {
            foreach (var g in LibraryAttributes.SplitGenres(track.Genre))
            {
                if (!buckets.TryGetValue(g, out var bucket))
                    bucket = (g, 0, new HashSet<string>(StringComparer.Ordinal));
                bucket.SongCount++;
                bucket.AlbumIds.Add(track.AlbumId);
                buckets[g] = bucket;
            }
        }

        var sorted = buckets.Values
            .OrderBy(b => b.Name, StringComparer.InvariantCultureIgnoreCase)
            .ToList();

        var json = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["genre"] = sorted.Select(b => new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["songCount"] = b.SongCount,
                ["albumCount"] = b.AlbumIds.Count,
                ["value"] = b.Name,
            }).ToList(),
        };

        var xml = new XElement(
            Ns + "genres",
            sorted.Select(b => new XElement(
                Ns + "genre",
                new XAttribute("songCount", b.SongCount.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("albumCount", b.AlbumIds.Count.ToString(CultureInfo.InvariantCulture)),
                b.Name)));

        return SubsonicResponseWriter.Ok(req, "genres", json, xml);
    }

    private static async Task<IResult> HandleGetRandomSongsAsync(
        SubsonicRequest req, SubsonicLibraryService libraryService, CancellationToken ct)
    {
        var size = Math.Clamp(req.GetInt("size") ?? 10, 1, 500);
        var genre = req.Get("genre")?.Trim();
        var fromYear = req.GetInt("fromYear");
        var toYear = req.GetInt("toYear");

        var snapshot = await libraryService.LoadAsync(ct);
        IEnumerable<SubsonicTrack> query = snapshot.Tracks;

        if (!string.IsNullOrWhiteSpace(genre))
            query = query.Where(t => !string.IsNullOrWhiteSpace(t.Genre) && string.Equals(t.Genre, genre, StringComparison.OrdinalIgnoreCase));
        if (fromYear is { } fy)
            query = query.Where(t => t.Year.HasValue && t.Year.Value >= fy);
        if (toYear is { } ty)
            query = query.Where(t => t.Year.HasValue && t.Year.Value <= ty);

        var songs = query.OrderBy(_ => Random.Shared.Next()).Take(size).ToList();

        var json = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["song"] = songs.Select(SubsonicSerializers.SongToJson).ToList(),
        };
        var xml = new XElement(
            Ns + "randomSongs",
            songs.Select(s => SubsonicSerializers.SongToXml(s, "song")));

        return SubsonicResponseWriter.Ok(req, "randomSongs", json, xml);
    }

    private static async Task<IResult> HandleGetSongsByGenreAsync(
        SubsonicRequest req, SubsonicLibraryService libraryService, CancellationToken ct)
    {
        var genre = req.Get("genre")?.Trim();
        if (string.IsNullOrWhiteSpace(genre))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.MissingParameter, "Required parameter 'genre' is missing.");

        var count = Math.Clamp(req.GetInt("count") ?? 10, 1, 500);
        var offset = Math.Max(0, req.GetInt("offset") ?? 0);

        var snapshot = await libraryService.LoadAsync(ct);
        var songs = snapshot.Tracks
            .Where(t => !string.IsNullOrWhiteSpace(t.Genre) && string.Equals(t.Genre, genre, StringComparison.OrdinalIgnoreCase))
            .Skip(offset)
            .Take(count)
            .ToList();

        var json = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["song"] = songs.Select(SubsonicSerializers.SongToJson).ToList(),
        };
        var xml = new XElement(
            Ns + "songsByGenre",
            songs.Select(s => SubsonicSerializers.SongToXml(s, "song")));

        return SubsonicResponseWriter.Ok(req, "songsByGenre", json, xml);
    }

    private static async Task<IResult> HandleSearch3Async(
        SubsonicRequest req, SubsonicLibraryService libraryService, CancellationToken ct)
    {
        var rawQuery = req.Get("query");
        if (rawQuery is null)
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.MissingParameter, "Required parameter 'query' is missing.");

        // OpenSubsonic clients frequently send query="" or query='""' to fetch all items.
        var query = rawQuery.Trim().Trim('"').Trim();
        var matchAll = query.Length == 0;

        var artistCount = Math.Clamp(req.GetInt("artistCount") ?? 20, 0, 500);
        var artistOffset = Math.Max(0, req.GetInt("artistOffset") ?? 0);
        var albumCount = Math.Clamp(req.GetInt("albumCount") ?? 20, 0, 500);
        var albumOffset = Math.Max(0, req.GetInt("albumOffset") ?? 0);
        var songCount = Math.Clamp(req.GetInt("songCount") ?? 20, 0, 500);
        var songOffset = Math.Max(0, req.GetInt("songOffset") ?? 0);

        var snapshot = await libraryService.LoadAsync(ct);

        var matchedArtists = (matchAll
                ? snapshot.Artists
                : snapshot.Artists.Where(a => a.Name.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .Skip(artistOffset)
            .Take(artistCount)
            .ToList();

        var matchedAlbums = (matchAll
                ? snapshot.Albums
                : snapshot.Albums.Where(a =>
                    a.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || a.Artist.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .Skip(albumOffset)
            .Take(albumCount)
            .ToList();

        var matchedSongs = (matchAll
                ? snapshot.Tracks
                : snapshot.Tracks.Where(s =>
                    s.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || s.Artist.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || s.Album.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .Skip(songOffset)
            .Take(songCount)
            .ToList();

        var json = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["artist"] = matchedArtists.Select(a => SubsonicSerializers.ArtistToJson(a, includeAlbums: false)).ToList(),
            ["album"] = matchedAlbums.Select(a => SubsonicSerializers.AlbumToJson(a, includeSongs: false)).ToList(),
            ["song"] = matchedSongs.Select(SubsonicSerializers.SongToJson).ToList(),
        };

        var xml = new XElement(
            Ns + "searchResult3",
            matchedArtists.Select(a => SubsonicSerializers.ArtistToXml(a, includeAlbums: false)),
            matchedAlbums.Select(a => SubsonicSerializers.AlbumToXml(a, includeSongs: false)),
            matchedSongs.Select(s => SubsonicSerializers.SongToXml(s, "song")));

        return SubsonicResponseWriter.Ok(req, "searchResult3", json, xml);
    }

    // -------------------------------------------------------------------------
    // Media endpoints (stream, download, getCoverArt)
    // -------------------------------------------------------------------------

    private static async Task<IResult> HandleStreamAsync(
        SubsonicRequest req,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        IPcmDecoder pcmDecoder,
        ITranscodeCacheService transcodeCache,
        CancellationToken ct)
    {
        var id = req.Get("id");
        if (string.IsNullOrWhiteSpace(id))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.MissingParameter, "Required parameter 'id' is missing.");

        if (!SubsonicIds.TryParseSongId(id, out var songId))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Song not found.");

        var found = await scopeResolver.ResolveSongMediaAsync(db, songId, ct);
        if (found is null)
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Song not found.");

        var rawFormat = req.Get("format")?.Trim().ToLowerInvariant();
        var maxBitRate = req.GetInt("maxBitRate");

        string? format = null;
        int? bitrate = null;
        var skipSmaller = true;

        if (!string.Equals(rawFormat, "raw", StringComparison.Ordinal))
        {
            if (!string.IsNullOrEmpty(rawFormat))
            {
                format = rawFormat switch
                {
                    "mp3" => "mp3",
                    "aac" or "m4a" => "aac",
                    "opus" or "ogg" => "opus",
                    "wav" => "wav",
                    _ => null,
                };

                if (format is null)
                    return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.Generic, $"Unsupported stream format '{rawFormat}'.");

                bitrate = SnapBitrate(maxBitRate);
                skipSmaller = false;
            }
            else if (maxBitRate is > 0)
            {
                format = "mp3";
                bitrate = SnapBitrate(maxBitRate);
                skipSmaller = true;
            }
        }

        return await SongsEndpoints.StreamSongFileAsync(
            found.Value.Song.DestinationPath,
            found.Value.Song.SourcePath,
            format,
            pcmDecoder,
            ct,
            includePaths: false,
            bitrate: bitrate,
            sourceExtension: found.Value.Song.Extension,
            sourceBitrate: found.Value.Song.Bitrate,
            skipSmaller: skipSmaller,
            transcodeCache: transcodeCache);
    }

    private static async Task<IResult> HandleDownloadAsync(
        SubsonicRequest req,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        IOptionsMonitor<MusicEnricherOptions> enricherOptions,
        ITranscodeCacheService transcodeCache,
        CancellationToken ct)
    {
        var id = req.Get("id");
        if (string.IsNullOrWhiteSpace(id))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.MissingParameter, "Required parameter 'id' is missing.");

        if (!SubsonicIds.TryParseSongId(id, out var songId))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Song not found.");

        var found = await scopeResolver.ResolveSongAsync(db, songId, ct);
        if (found is null)
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Song not found.");

        return await SongsEndpoints.DownloadSong(
            songId,
            format: null,
            db,
            scopeResolver,
            enricherOptions,
            ct,
            transcodeCache: transcodeCache);
    }

    private static async Task<IResult> HandleGetCoverArtAsync(
        SubsonicRequest req,
        HttpContext http,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        SubsonicLibraryService libraryService,
        ICoverArtResolver coverArtResolver,
        ICoverThumbnailService thumbnails,
        ICoverResolutionCache coverCache,
        IPlaylistCoverStore playlistCoverStore,
        CancellationToken ct)
    {
        var id = req.Get("id");
        if (string.IsNullOrWhiteSpace(id))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.MissingParameter, "Required parameter 'id' is missing.");

        var size = req.GetInt("size");
        var trimmed = id.Trim();
        int? targetSongId = null;

        if (SubsonicIds.IsPlaylistId(trimmed) && SubsonicIds.TryParsePlaylistId(trimmed, out var playlistId))
        {
            var playlist = await db.Playlists.AsNoTracking().Include(p => p.Entries)
                .FirstOrDefaultAsync(p => p.Id == playlistId, ct);
            if (playlist is null)
                return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Cover art not found.");

            if (!string.IsNullOrWhiteSpace(playlist.CoverImagePath) && playlistCoverStore.Exists(playlist.CoverImagePath))
                return Results.File(playlist.CoverImagePath, playlist.CoverContentType ?? "image/jpeg");

            var dtos = await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct);
            if (dtos.Count > 0 && dtos[0].SongIds.Count > 0)
                targetSongId = dtos[0].SongIds[0];
        }
        else if (SubsonicIds.IsAlbumId(trimmed))
        {
            var snapshot = await libraryService.LoadAsync(ct);
            if (snapshot.AlbumsById.TryGetValue(trimmed, out var album)
                && album.CoverArtId is not null
                && SubsonicIds.TryParseSongId(album.CoverArtId, out var albumCoverSongId))
            {
                targetSongId = albumCoverSongId;
            }
        }
        else if (SubsonicIds.IsArtistId(trimmed))
        {
            var snapshot = await libraryService.LoadAsync(ct);
            if (snapshot.ArtistsById.TryGetValue(trimmed, out var artist)
                && artist.CoverArtId is not null
                && SubsonicIds.TryParseSongId(artist.CoverArtId, out var artistCoverSongId))
            {
                targetSongId = artistCoverSongId;
            }
        }
        else if (SubsonicIds.TryParseSongId(trimmed, out var parsedSongId))
        {
            targetSongId = parsedSongId;
        }

        if (targetSongId is null)
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Cover art not found.");

        var coverResult = await SongsEndpoints.GetSongCover(
            targetSongId.Value,
            db,
            scopeResolver,
            coverArtResolver,
            thumbnails,
            coverCache,
            http,
            size,
            v: null,
            ct);

        if (coverResult is Microsoft.AspNetCore.Http.HttpResults.NotFound
            or Microsoft.AspNetCore.Http.HttpResults.NotFound<object>)
        {
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Cover art not found.");
        }

        return coverResult;
    }

    private static int SnapBitrate(int? maxBitRate)
    {
        if (maxBitRate is not > 0)
            return StreamFormats.DefaultBitrate;
        if (maxBitRate <= 128)
            return 128;
        if (maxBitRate <= 192)
            return 192;
        if (maxBitRate <= 256)
            return 256;
        return 320;
    }

    // -------------------------------------------------------------------------
    // Playlist endpoints
    // -------------------------------------------------------------------------

    private static async Task<IResult> HandleGetPlaylistsAsync(
        SubsonicRequest req,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ILibraryScopeResolver scopeResolver,
        SubsonicLibraryService libraryService,
        CancellationToken ct)
    {
        var (playlists, sources) = await PlaylistProjection.LoadWithSourcePlaylistsAsync(db, currentUser.UserId, ct);
        var dtos = (await PlaylistProjection.BuildAsync(db, scopeResolver, playlists, ct, sources))
            .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(p => p.Id)
            .ToList();

        var snapshot = await libraryService.LoadAsync(ct);
        var ownerName = currentUser.User?.Email ?? "user";

        var jsonPlaylists = new List<Dictionary<string, object?>>(dtos.Count);
        var xmlPlaylists = new List<XElement>(dtos.Count);

        foreach (var dto in dtos)
        {
            var entries = ResolvePlaylistEntries(dto, snapshot);
            jsonPlaylists.Add(SubsonicSerializers.PlaylistToJson(dto, ownerName, entries, includeEntries: false));
            xmlPlaylists.Add(SubsonicSerializers.PlaylistToXml(dto, ownerName, entries, includeEntries: false));
        }

        var json = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["playlist"] = jsonPlaylists,
        };
        var xml = new XElement(Ns + "playlists", xmlPlaylists);

        return SubsonicResponseWriter.Ok(req, "playlists", json, xml);
    }

    private static async Task<IResult> HandleGetPlaylistAsync(
        SubsonicRequest req,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ILibraryScopeResolver scopeResolver,
        SubsonicLibraryService libraryService,
        CancellationToken ct)
    {
        var id = req.Get("id");
        if (string.IsNullOrWhiteSpace(id))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.MissingParameter, "Required parameter 'id' is missing.");

        if (!SubsonicIds.TryParsePlaylistId(id, out var playlistId))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Playlist not found.");

        var playlist = await db.Playlists.AsNoTracking().Include(p => p.Entries)
            .FirstOrDefaultAsync(p => p.Id == playlistId, ct);
        if (playlist is null)
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Playlist not found.");

        var dto = (await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0];
        var snapshot = await libraryService.LoadAsync(ct);
        var entries = ResolvePlaylistEntries(dto, snapshot);
        var ownerName = currentUser.User?.Email ?? "user";

        return SubsonicResponseWriter.Ok(
            req,
            "playlist",
            SubsonicSerializers.PlaylistToJson(dto, ownerName, entries, includeEntries: true),
            SubsonicSerializers.PlaylistToXml(dto, ownerName, entries, includeEntries: true));
    }

    private static async Task<IResult> HandleCreatePlaylistAsync(
        SubsonicRequest req,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ILibraryScopeResolver scopeResolver,
        IOwnerLookupService ownerLookup,
        LibraryPlaylistExportQueue exportQueue,
        SubsonicLibraryService libraryService,
        CancellationToken ct)
    {
        var playlistIdParam = req.Get("playlistId");
        var nameParam = req.Get("name")?.Trim();
        var requestedSongIds = ParseSongIds(req.GetAll("songId"));

        if (requestedSongIds.Count > PlaylistsEndpoints.MaxSongsPerRequest)
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.Generic, "Too many songs in playlist request.");

        var scope = await scopeResolver.ResolveAsync(db, ct);
        var playable = await PlaylistTracks.PlayableForCallerAsync(db, scope, requestedSongIds, ct);
        var now = DateTime.UtcNow;
        Playlist playlist;

        if (!string.IsNullOrWhiteSpace(playlistIdParam))
        {
            if (!SubsonicIds.TryParsePlaylistId(playlistIdParam, out var existingId))
                return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Playlist not found.");

            var existing = await db.Playlists.Include(p => p.Entries).Include(p => p.Collaborators)
                .FirstOrDefaultAsync(p => p.Id == existingId, ct);
            if (existing is null)
                return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Playlist not found.");
            var renames = !string.IsNullOrWhiteSpace(nameParam) && nameParam != existing.Name;
            if (RefusePlaylistWrite(req, existing, currentUser, details: renames, tracks: true) is { } refused)
                return refused;
            if (existing.IsSmart)
                return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotAuthorized, "Smart playlists cannot be manually edited.");

            if (!string.IsNullOrWhiteSpace(nameParam))
                existing.Name = nameParam.Length > PlaylistsEndpoints.MaxNameLength ? nameParam[..PlaylistsEndpoints.MaxNameLength] : nameParam;

            // A song that stays keeps who added it, and when.
            var kept = existing.Entries.GroupBy(e => e.SongId).ToDictionary(g => g.Key, g => g.First());
            db.PlaylistEntries.RemoveRange(existing.Entries);
            existing.Entries.Clear();

            var pos = 0;
            foreach (var songId in requestedSongIds.Where(playable.ContainsKey).Select(id => playable[id]).Distinct())
                existing.Entries.Add(new PlaylistEntry
                {
                    SongId = songId,
                    Position = pos++,
                    AddedByUserId = kept.TryGetValue(songId, out var before) ? before.AddedByUserId : currentUser.UserId,
                    AddedAtUtc = before?.AddedAtUtc ?? now,
                });

            existing.UpdatedAtUtc = now;
            await db.SaveChangesAsync(ct);
            playlist = existing;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(nameParam))
                return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.MissingParameter, "Required parameter 'name' or 'playlistId' is missing.");

            var normalizedName = nameParam.Length > PlaylistsEndpoints.MaxNameLength
                ? nameParam[..PlaylistsEndpoints.MaxNameLength]
                : nameParam;

            playlist = new Playlist
            {
                OwnerUserId = currentUser.UserId,
                Name = normalizedName,
                ExportToLibrary = true,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
            };

            var pos = 0;
            foreach (var songId in requestedSongIds.Where(playable.ContainsKey).Select(id => playable[id]).Distinct())
                playlist.Entries.Add(new PlaylistEntry { SongId = songId, Position = pos++, AddedByUserId = currentUser.UserId, AddedAtUtc = now });

            db.Playlists.Add(playlist);
            await db.SaveChangesAsync(ct);
        }

        if (currentUser.UserId == ownerLookup.OwnerUserId)
            exportQueue.Request();

        var dto = (await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0];
        var snapshot = await libraryService.LoadAsync(ct);
        var entries = ResolvePlaylistEntries(dto, snapshot);
        var ownerName = currentUser.User?.Email ?? "user";

        return SubsonicResponseWriter.Ok(
            req,
            "playlist",
            SubsonicSerializers.PlaylistToJson(dto, ownerName, entries, includeEntries: true),
            SubsonicSerializers.PlaylistToXml(dto, ownerName, entries, includeEntries: true));
    }

    private static async Task<IResult> HandleUpdatePlaylistAsync(
        SubsonicRequest req,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ILibraryScopeResolver scopeResolver,
        IOwnerLookupService ownerLookup,
        LibraryPlaylistExportQueue exportQueue,
        CancellationToken ct)
    {
        var playlistIdParam = req.Get("playlistId");
        if (string.IsNullOrWhiteSpace(playlistIdParam))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.MissingParameter, "Required parameter 'playlistId' is missing.");

        if (!SubsonicIds.TryParsePlaylistId(playlistIdParam, out var playlistId))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Playlist not found.");

        var playlist = await db.Playlists.Include(p => p.Entries).Include(p => p.Collaborators)
            .FirstOrDefaultAsync(p => p.Id == playlistId, ct);
        if (playlist is null)
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Playlist not found.");

        var toAdd = ParseSongIds(req.GetAll("songIdToAdd"));
        var toRemoveIndices = req.GetAll("songIndexToRemove")
            .Select(raw => int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) ? idx : -1)
            .Where(idx => idx >= 0)
            .Distinct()
            .OrderDescending()
            .ToList();

        var changesDetails = !string.IsNullOrWhiteSpace(req.Get("name")) || req.ContainsKey("comment");
        var changesTracks = toAdd.Count > 0 || toRemoveIndices.Count > 0;
        if (RefusePlaylistWrite(req, playlist, currentUser, changesDetails, changesTracks) is { } refused)
            return refused;

        if (playlist.IsSmart && (toAdd.Count > 0 || toRemoveIndices.Count > 0))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotAuthorized, "Smart playlists cannot be manually edited.");

        var nameParam = req.Get("name");
        if (!string.IsNullOrWhiteSpace(nameParam))
        {
            var trimmed = nameParam.Trim();
            playlist.Name = trimmed.Length > PlaylistsEndpoints.MaxNameLength
                ? trimmed[..PlaylistsEndpoints.MaxNameLength]
                : trimmed;
        }

        if (req.ContainsKey("comment"))
        {
            var comment = req.Get("comment")?.Trim();
            playlist.Description = string.IsNullOrEmpty(comment)
                ? null
                : (comment.Length > PlaylistsEndpoints.MaxDescriptionLength ? comment[..PlaylistsEndpoints.MaxDescriptionLength] : comment);
        }

        var now = DateTime.UtcNow;

        if (toRemoveIndices.Count > 0)
        {
            var orderedEntries = playlist.Entries.OrderBy(e => e.Position).ThenBy(e => e.Id).ToList();
            foreach (var index in toRemoveIndices)
            {
                if (index < orderedEntries.Count)
                {
                    var entry = orderedEntries[index];
                    playlist.Entries.Remove(entry);
                    db.PlaylistEntries.Remove(entry);
                }
            }

            var reindexed = playlist.Entries.OrderBy(e => e.Position).ThenBy(e => e.Id).ToList();
            for (var i = 0; i < reindexed.Count; i++)
                reindexed[i].Position = i;
        }

        if (toAdd.Count > 0)
        {
            var scope = await scopeResolver.ResolveAsync(db, ct);
            var playable = await PlaylistTracks.PlayableForCallerAsync(db, scope, toAdd, ct);
            var present = playlist.Entries.Select(e => e.SongId).ToHashSet();
            var nextPos = playlist.Entries.Count == 0 ? 0 : playlist.Entries.Max(e => e.Position) + 1;

            foreach (var requestedId in toAdd)
            {
                if (!playable.TryGetValue(requestedId, out var resolvedId))
                    continue;
                if (!present.Add(resolvedId))
                    continue;
                playlist.Entries.Add(new PlaylistEntry { SongId = resolvedId, Position = nextPos++, AddedByUserId = currentUser.UserId, AddedAtUtc = now });
            }
        }

        playlist.UpdatedAtUtc = now;
        await db.SaveChangesAsync(ct);

        if (currentUser.UserId == ownerLookup.OwnerUserId)
            exportQueue.Request();

        return SubsonicResponseWriter.Ok(req);
    }

    /// <summary>
    /// The playlist query filter also returns playlists the caller only collaborates on, so every write
    /// checks the role here, by the web app's rules: the owner changes the name and description, the
    /// owner and editors change the tracks, a viewer changes nothing.
    /// </summary>
    private static IResult? RefusePlaylistWrite(
        SubsonicRequest req, Playlist playlist, ICurrentUserAccessor currentUser, bool details, bool tracks)
    {
        if (details && !PlaylistsEndpoints.IsPlaylistOwner(playlist, currentUser))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotAuthorized, "Only the playlist owner can change its name or description.");
        if ((tracks || !details) && !PlaylistsEndpoints.CanEditTracks(playlist, currentUser))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotAuthorized, "Only the playlist owner and its editors can change its tracks.");
        return null;
    }

    private static async Task<IResult> HandleDeletePlaylistAsync(
        SubsonicRequest req,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ILibraryPlaylistExporter exporter,
        IPlaylistCoverStore coverStore,
        CancellationToken ct)
    {
        var id = req.Get("id");
        if (string.IsNullOrWhiteSpace(id))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.MissingParameter, "Required parameter 'id' is missing.");

        if (!SubsonicIds.TryParsePlaylistId(id, out var playlistId))
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Playlist not found.");

        var result = await PlaylistsEndpoints.DeletePlaylist(playlistId, db, exporter, coverStore, ct, currentUser);
        if (result is IStatusCodeHttpResult statusResult)
        {
            if (statusResult.StatusCode == StatusCodes.Status404NotFound)
                return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Playlist not found.");
            if (statusResult.StatusCode >= 400)
                return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotAuthorized, "This playlist cannot be deleted.");
        }

        return SubsonicResponseWriter.Ok(req);
    }

    // -------------------------------------------------------------------------
    // Interaction endpoints (star, unstar, getStarred2, scrobble)
    // -------------------------------------------------------------------------

    private static async Task<IResult> HandleStarAsync(
        SubsonicRequest req,
        bool isStar,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        ICurrentUserAccessor currentUser,
        SubsonicLibraryService libraryService,
        INavidromeLikeEnqueuer navidrome,
        ITrackSyncEnqueuer trackSync,
        ISpotifyLikeMirrorTrigger spotifyLikes,
        CancellationToken ct)
    {
        var songIds = ParseSongIds(req.GetAll("id"));
        var albumIds = req.GetAll("albumId");
        var artistIds = req.GetAll("artistId");

        if (songIds.Count == 0 && albumIds.Count == 0 && artistIds.Count == 0)
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.MissingParameter, "At least one 'id', 'albumId', or 'artistId' parameter is required.");

        if (albumIds.Count > 0 || artistIds.Count > 0)
        {
            var snapshot = await libraryService.LoadAsync(ct);
            foreach (var albumId in albumIds)
            {
                if (snapshot.AlbumsById.TryGetValue(albumId.Trim(), out var album))
                    songIds.AddRange(album.Songs.Select(s => s.Id));
            }
            foreach (var artistId in artistIds)
            {
                if (snapshot.ArtistsById.TryGetValue(artistId.Trim(), out var artist))
                    songIds.AddRange(artist.Albums.SelectMany(a => a.Songs).Select(s => s.Id));
            }
        }

        var distinctIds = songIds.Distinct().ToList();
        var anyFound = false;

        foreach (var songId in distinctIds)
        {
            var result = isStar
                ? await SongsEndpoints.LikeSong(songId, db, scopeResolver, currentUser, navidrome, trackSync, spotifyLikes, ct)
                : await SongsEndpoints.UnlikeSong(songId, db, scopeResolver, currentUser, navidrome, trackSync, spotifyLikes, ct);

            if (result is not IStatusCodeHttpResult { StatusCode: StatusCodes.Status404NotFound })
                anyFound = true;
        }

        if (!anyFound && distinctIds.Count > 0)
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Song not found.");

        return SubsonicResponseWriter.Ok(req);
    }

    private static async Task<IResult> HandleGetStarred2Async(
        SubsonicRequest req, SubsonicLibraryService libraryService, CancellationToken ct)
    {
        var snapshot = await libraryService.LoadAsync(ct);
        var starredSongs = snapshot.Tracks
            .Where(t => t.LikedAtUtc.HasValue)
            .OrderByDescending(t => t.LikedAtUtc)
            .ToList();

        var json = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["artist"] = Array.Empty<object>(),
            ["album"] = Array.Empty<object>(),
            ["song"] = starredSongs.Select(SubsonicSerializers.SongToJson).ToList(),
        };

        var xml = new XElement(
            Ns + "starred2",
            starredSongs.Select(s => SubsonicSerializers.SongToXml(s, "song")));

        return SubsonicResponseWriter.Ok(req, "starred2", json, xml);
    }

    private static async Task<IResult> HandleScrobbleAsync(
        SubsonicRequest req,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        ICurrentUserAccessor currentUser,
        ScrobbleWakeSignal scrobbleSignal,
        CancellationToken ct)
    {
        var rawIds = req.GetAll("id");
        if (rawIds.Count == 0)
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.MissingParameter, "Required parameter 'id' is missing.");

        var submission = req.GetBool("submission") ?? true;
        var rawTimes = req.GetAll("time");
        var anySucceeded = false;

        for (var i = 0; i < rawIds.Count; i++)
        {
            if (!SubsonicIds.TryParseSongId(rawIds[i], out var songId))
                continue;

            if (!submission)
            {
                var npResult = await ScrobblingEndpoints.ReportNowPlaying(
                    new ScrobbleNowPlayingRequest(songId),
                    db,
                    scopeResolver,
                    currentUser,
                    scrobbleSignal,
                    ct);
                if (npResult is not IStatusCodeHttpResult { StatusCode: StatusCodes.Status404NotFound })
                    anySucceeded = true;
            }
            else
            {
                DateTime? playedAtUtc = null;
                if (i < rawTimes.Count && long.TryParse(rawTimes[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var epochMs))
                    playedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(epochMs).UtcDateTime;

                var playResult = await SongsEndpoints.ReportPlayed(songId, db, scopeResolver, currentUser, ct);
                if (playResult is IStatusCodeHttpResult { StatusCode: StatusCodes.Status404NotFound })
                    continue;

                anySucceeded = true;

                await ScrobblingEndpoints.SubmitScrobble(
                    new SubmitScrobbleRequest(songId, playedAtUtc),
                    db,
                    scopeResolver,
                    currentUser,
                    scrobbleSignal,
                    ct);
            }
        }

        if (!anySucceeded)
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.NotFound, "Song not found.");

        return SubsonicResponseWriter.Ok(req);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static List<int> ParseSongIds(IReadOnlyList<string> rawIds)
    {
        var list = new List<int>(rawIds.Count);
        foreach (var raw in rawIds)
        {
            if (SubsonicIds.TryParseSongId(raw, out var parsed))
                list.Add(parsed);
        }
        return list;
    }

    private static List<SubsonicTrack> ResolvePlaylistEntries(
        PlaylistsEndpoints.PlaylistDto dto, SubsonicLibrarySnapshot snapshot)
    {
        var entries = new List<SubsonicTrack>(dto.SongIds.Count);
        foreach (var songId in dto.SongIds)
        {
            if (snapshot.TracksById.TryGetValue(songId, out var track))
                entries.Add(track);
        }
        return entries;
    }
}
