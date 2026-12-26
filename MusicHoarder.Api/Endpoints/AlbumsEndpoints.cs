using System.IO.Abstractions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Contracts;
using MusicHoarder.Api.Downloads;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Enrichment.AlbumTracklist;
using MusicHoarder.Api.History;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Quality;
using MusicHoarder.Api.Settings;

namespace MusicHoarder.Api.Endpoints;

public static class AlbumsEndpoints
{
    public static IEndpointRouteBuilder MapAlbumsEndpoints(this IEndpointRouteBuilder app)
    {
        // GET /api/albums has no RequireAdmin so members and the demo can browse albums (scoped to
        // the caller's own + shared rows, without host paths for members). /detail and /timeline
        // inspect canonical albums and folder-level write events, so they are admin-only.
        app.MapGet("/api/albums", ListAlbums)
            .WithName("ListAlbums")
            .WithSummary("Every album the caller may see, grouped server-side: destination folder first, then folded by name. Carries track ids rather than track rows — clients join them against GET /songs.")
            .WithTags("Library")
            .WithLibraryChangeEtag();

        app.MapGet("/api/albums/download", DownloadAlbum)
            .WithName("DownloadAlbum")
            .WithSummary("Download an authorized album as a streaming uncompressed ZIP archive.")
            .WithTags("Library");

        app.MapGet("/api/genres", ListGenres)
            .WithName("ListGenres")
            .WithSummary("Normalized genre index across the caller's visible library (own + shared rows), splitting multi-value ';'-joined genre tags with album and track counts.")
            .WithTags("Library")
            .WithLibraryChangeEtag();

        app.MapGet("/api/decades", ListDecades)
            .WithName("ListDecades")
            .WithSummary("Release decade index across the caller's visible library (own + shared rows), including an Unknown bucket for tracks without a year.")
            .WithTags("Library")
            .WithLibraryChangeEtag();

        app.MapGet("/api/albums/detail", GetAlbumDetail)
            .WithName("GetAlbumDetail")
            .WithSummary("Combined per-album payload: reconciled canonical tracklist (owned-annotated) plus the latest reconciliation grade, resolved in one request.")
            .WithTags("Library")
            .RequireAdmin();

        app.MapPost("/api/albums/canonical-status", GetCanonicalStatuses)
            .WithName("GetAlbumCanonicalStatuses")
            .WithSummary("Batch link-status (linked / localOnly / pending) for a list of albums, for the library grid badges.")
            .WithTags("Library")
            .RequireAdmin();

        app.MapGet("/api/albums/timeline", GetAlbumTimeline)
            .WithName("GetAlbumTimeline")
            .WithSummary("Chronological provenance timeline for an album: discovery, per-provider enrichment rollups, canonical resolution, AI grades, and destination writes.")
            .WithTags("Library")
            .RequireAdmin();

        app.MapPost("/api/albums/tracks/{canonicalTrackId:int}/acquire", AcquireCanonicalTrack)
            .WithName("AcquireCanonicalTrack")
            .WithSummary("Queue one missing canonical album track for download (the manual counterpart to the album-completion sweep).")
            .WithTags("Library")
            .RequireAdmin();

        app.MapPatch("/api/albums/metadata", UpdateAlbumMetadata)
            .WithName("UpdateAlbumMetadata")
            .WithSummary("Batch-update shared metadata tags across all target album tracks and lock manual approval.")
            .WithTags("Library")
            .RequireAdmin();

        app.MapPut("/api/albums/cover", UploadAlbumCover)
            .WithName("UploadAlbumCover")
            .WithSummary("Upload a custom cover image for all destination folders of an album's target tracks.")
            .WithTags("Library")
            .RequireAdmin()
            .DisableAntiforgery();

        return app;
    }

    /// <summary>
    /// The album list. One definition of what an album is, for every client — see
    /// <see cref="AlbumProjection"/> for the rules, which used to live in full in both of them.
    ///
    /// <para>
    /// Scoped exactly like <c>GET /songs</c>: the caller's own rows behind the ambient tenancy
    /// filter, plus anything shared with them. The granted half is built through
    /// <see cref="SharedSongProjection.BuildAlbumRowsAsync"/> rather than from the entities, and
    /// that is load-bearing rather than tidy — it enforces the <see cref="SharedSongRowDto"/>
    /// published surface for a row you do not own, so grouping through it is what stops a
    /// grantor's destination folders deciding the grantee's album cards, and stops their private
    /// Spotify save history deciding the order of the grid. A grantee groups by name, as they do
    /// today.
    /// </para>
    ///
    /// <para>
    /// No <c>RequireAdmin</c>, matching the other album GETs: the demo account must be able to browse,
    /// auth is mandatory via <c>RequireAuthMiddleware</c>, and the own-rows half reads through the
    /// ambient filter, so it only ever holds the caller's rows. A caller whose self slice does not
    /// <see cref="LibrarySlice.ShowsHostDetails"/> groups those rows by name, as a grantee does, so no
    /// card key is a folder on the server. No <c>ExcludingDemoTenant()</c> either — that guards
    /// all-tenant sweeps running with the filter off, and this is a request-path read where a demo
    /// session should see the demo library.
    /// </para>
    ///
    /// <para>
    /// The route answers <c>304</c> from <see cref="LibraryChangeStamp"/>, like <c>GET /songs</c>,
    /// and reads nothing that list does not: the caller's songs and save dates, and what is shared
    /// with them. The five parameters reach the ETag through the query string, and
    /// <see cref="AlbumProjection"/> is a pure function of the rows. A new read here, or a rule
    /// there that looks at the clock, has to go into the stamp in the same change.
    /// </para>
    /// </summary>
    /// <param name="builtOnly">
    /// Only songs that reached the destination library — what the grid shows. False also groups
    /// unbuilt rows, which is what the song-detail panel resolves a song's album context against.
    /// </param>
    /// <param name="merge">Fold cards that are the same album under different destination folders.</param>
    /// <param name="artist">Narrow to one artist first, matching the album/track credit or any discrete one.</param>
    /// <param name="year">A year, or "unknown" for the no-year bucket.</param>
    /// <param name="unreleased">Narrow to tracker-confirmed and likely-unreleased material.</param>
    /// <param name="genre">Narrow to tracks carrying this genre (matched case-insensitively across ';'-joined values).</param>
    /// <param name="decade">Narrow to a release decade (e.g. "1990s", "1990", or "unknown").</param>
    /// <param name="format">Narrow to audio format ("lossless" or "lossy").</param>
    internal static async Task<IResult> ListAlbums(
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        CancellationToken ct,
        bool builtOnly = true,
        bool merge = true,
        string? artist = null,
        string? year = null,
        bool unreleased = false,
        string? genre = null,
        string? decade = null,
        string? format = null,
        HttpContext? http = null,
        OwnLibraryCache? ownLibraries = null)
    {
        var (_, albums) = await LoadAlbumsAsync(
            db, scopeResolver, ct, builtOnly, merge, artist, year, unreleased, genre, decade, format, http, ownLibraries);

        return Results.Ok(new { Count = albums.Count, Albums = albums });
    }

    internal static async Task<IResult> DownloadAlbum(
        string? key,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct,
        bool builtOnly = true,
        bool merge = true,
        string? artist = null,
        string? year = null,
        bool unreleased = false,
        HttpContext? http = null,
        OwnLibraryCache? ownLibraries = null,
        ZipDownloadConcurrencyGate? zipGate = null,
        string? genre = null,
        string? decade = null,
        string? format = null)
    {
        if (!options.Value.EnableDownloads)
            return DownloadFilename.DownloadsDisabled();

        if (string.IsNullOrWhiteSpace(key))
            return Results.BadRequest(new { message = "An album key is required." });

        var (scope, albums) = await LoadAlbumsAsync(
            db, scopeResolver, ct, builtOnly, merge, artist, year, unreleased, genre, decade, format, http, ownLibraries);

        var album = albums.FirstOrDefault(a =>
            string.Equals(a.Key, key, StringComparison.Ordinal)
            || a.FolderKeys.Contains(key, StringComparer.Ordinal)
            || string.Equals(a.NameKey, key, StringComparison.OrdinalIgnoreCase));

        if (album is null || album.TrackIds.Count == 0)
            return Results.NotFound(new { message = "Album not found." });

        var targetIds = album.TrackIds.Distinct().ToList();
        var songsById = new Dictionary<int, AlbumDownloadSong>(targetIds.Count);

        foreach (var slice in scope.Slices)
        {
            var remaining = targetIds.Where(id => !songsById.ContainsKey(id)).ToList();
            if (remaining.Count == 0)
                break;

            var sliceSongs = await scope.SongsFor(db, slice)
                .AsNoTracking()
                .Where(s => remaining.Contains(s.Id) && s.DeletedAtUtc == null)
                .Select(s => new AlbumDownloadSong(
                    s.Id,
                    s.DestinationPath,
                    s.SourcePath,
                    s.FileName,
                    s.Extension,
                    s.Artist,
                    s.AlbumArtist,
                    s.Title,
                    s.TrackNumber))
                .ToListAsync(ct);

            foreach (var s in sliceSongs)
                songsById.TryAdd(s.Id, s);
        }

        var entries = new List<ZipTrackEntry>(album.TrackIds.Count);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var position = 0;

        foreach (var trackId in album.TrackIds)
        {
            if (!songsById.TryGetValue(trackId, out var song))
                continue;

            var filePath = SongsEndpoints.ResolveAudioFilePath(song.DestinationPath, song.SourcePath);
            if (filePath is null)
                continue;

            var fileInfo = new FileInfo(filePath);
            if (!fileInfo.Exists)
                continue;

            position++;
            var ext = Path.GetExtension(filePath);
            if (string.IsNullOrWhiteSpace(ext))
                ext = song.Extension;

            var entryName = DownloadFilename.UniqueZipEntryName(
                position,
                song.TrackNumber,
                song.Artist ?? song.AlbumArtist,
                song.Title,
                song.FileName,
                ext,
                includeArtist: false,
                usedNames);

            entries.Add(new ZipTrackEntry(entryName, filePath, fileInfo.Length));
        }

        if (entries.Count == 0)
            return Results.NotFound(new { message = "No downloadable audio files found for this album." });

        var limitError = ZipArchiveStreamResult.ValidateLimits(entries, options.Value);
        if (limitError is not null)
            return limitError;

        var archiveName = DownloadFilename.ForAlbumArchive(album.Artist, album.Title);
        return new ZipArchiveStreamResult(archiveName, entries, zipGate);
    }

    private sealed record AlbumDownloadSong(
        int Id,
        string? DestinationPath,
        string SourcePath,
        string FileName,
        string Extension,
        string? Artist,
        string? AlbumArtist,
        string? Title,
        int? TrackNumber);

    internal static async Task<IResult> ListGenres(
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        CancellationToken ct,
        bool builtOnly = true,
        string? format = null,
        HttpContext? http = null,
        OwnLibraryCache? ownLibraries = null)
    {
        var (_, ownRows, sharedRows) = await LoadVisibleRowsAsync(
            db, scopeResolver, builtOnly, unreleased: false, http, ownLibraries, ct);

        var buckets = new Dictionary<string, (string Label, List<AlbumTrackRow> Rows)>(StringComparer.OrdinalIgnoreCase);
        void Collect(List<AlbumTrackRow> source)
        {
            foreach (var row in source)
            {
                if (!string.IsNullOrWhiteSpace(format) && !LibraryAttributes.MatchesFormat(row.Extension, format))
                    continue;

                foreach (var genre in LibraryAttributes.SplitGenres(row.Genre))
                {
                    if (!buckets.TryGetValue(genre, out var bucket))
                    {
                        bucket = (genre, []);
                        buckets[genre] = bucket;
                    }
                    bucket.Rows.Add(row);
                }
            }
        }

        Collect(ownRows);
        Collect(sharedRows);

        var genres = new List<GenreIndexItemDto>(buckets.Count);
        foreach (var (_, (label, bucketRows)) in buckets)
        {
            var albums = AlbumProjection.Build(bucketRows, merge: true);
            long byteSize = 0;
            var durationSeconds = 0;
            int? coverSongId = null;
            var coverArtist = label;
            var coverTitle = label;

            foreach (var row in bucketRows)
            {
                byteSize += row.FileSizeBytes;
                durationSeconds += row.DurationSeconds ?? 0;
                if (coverSongId is null && row.HasCoverArt)
                {
                    coverSongId = row.Id;
                    coverArtist = row.AlbumArtist.TrimToNull() ?? row.Artist.TrimToNull() ?? AlbumProjection.UnknownArtist;
                    coverTitle = row.Album.TrimToNull() ?? label;
                }
            }

            genres.Add(new GenreIndexItemDto
            {
                Key = label,
                Label = label,
                AlbumCount = albums.Count,
                TrackCount = bucketRows.Count,
                ByteSize = byteSize,
                DurationSeconds = durationSeconds,
                CoverSongId = coverSongId,
                CoverArtist = coverArtist,
                CoverTitle = coverTitle,
            });
        }

        genres.Sort((a, b) => StringComparer.InvariantCultureIgnoreCase.Compare(a.Label, b.Label));

        return Results.Ok(new { Count = genres.Count, Genres = genres });
    }

    internal static async Task<IResult> ListDecades(
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        CancellationToken ct,
        bool builtOnly = true,
        string? format = null,
        HttpContext? http = null,
        OwnLibraryCache? ownLibraries = null)
    {
        var (_, ownRows, sharedRows) = await LoadVisibleRowsAsync(
            db, scopeResolver, builtOnly, unreleased: false, http, ownLibraries, ct);

        var buckets = new Dictionary<string, (string Label, int? StartYear, List<AlbumTrackRow> Rows)>(StringComparer.OrdinalIgnoreCase);
        void Collect(List<AlbumTrackRow> source)
        {
            foreach (var row in source)
            {
                if (!string.IsNullOrWhiteSpace(format) && !LibraryAttributes.MatchesFormat(row.Extension, format))
                    continue;

                var (key, label, startYear) = LibraryAttributes.DecadeBucketFor(row.Year);
                if (!buckets.TryGetValue(key, out var bucket))
                {
                    bucket = (label, startYear, []);
                    buckets[key] = bucket;
                }
                bucket.Rows.Add(row);
            }
        }

        Collect(ownRows);
        Collect(sharedRows);

        var decades = new List<DecadeIndexItemDto>(buckets.Count);
        foreach (var (key, (label, startYear, bucketRows)) in buckets)
        {
            var albums = AlbumProjection.Build(bucketRows, merge: true);
            long byteSize = 0;
            var durationSeconds = 0;
            int? coverSongId = null;
            var coverArtist = label;
            var coverTitle = label;

            foreach (var row in bucketRows)
            {
                byteSize += row.FileSizeBytes;
                durationSeconds += row.DurationSeconds ?? 0;
                if (coverSongId is null && row.HasCoverArt)
                {
                    coverSongId = row.Id;
                    coverArtist = row.AlbumArtist.TrimToNull() ?? row.Artist.TrimToNull() ?? AlbumProjection.UnknownArtist;
                    coverTitle = row.Album.TrimToNull() ?? label;
                }
            }

            decades.Add(new DecadeIndexItemDto
            {
                Key = key,
                Label = label,
                StartYear = startYear,
                AlbumCount = albums.Count,
                TrackCount = bucketRows.Count,
                ByteSize = byteSize,
                DurationSeconds = durationSeconds,
                CoverSongId = coverSongId,
                CoverArtist = coverArtist,
                CoverTitle = coverTitle,
            });
        }

        decades.Sort((a, b) =>
        {
            if (a.StartYear is null && b.StartYear is null) return 0;
            if (a.StartYear is null) return 1;
            if (b.StartYear is null) return -1;
            return b.StartYear.Value.CompareTo(a.StartYear.Value);
        });

        return Results.Ok(new { Count = decades.Count, Decades = decades });
    }

    private static async Task<(ILibraryScope Scope, List<AlbumSummaryDto> Albums)> LoadAlbumsAsync(
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        CancellationToken ct,
        bool builtOnly,
        bool merge,
        string? artist,
        string? year,
        bool unreleased,
        string? genre,
        string? decade,
        string? format,
        HttpContext? http,
        OwnLibraryCache? ownLibraries)
    {
        var (scope, ownRows, sharedRows) = await LoadVisibleRowsAsync(
            db, scopeResolver, builtOnly, unreleased, http, ownLibraries, ct);

        var hasAttributeFilter = !string.IsNullOrWhiteSpace(artist)
            || !string.IsNullOrWhiteSpace(year)
            || !string.IsNullOrWhiteSpace(genre)
            || !string.IsNullOrWhiteSpace(decade)
            || !string.IsNullOrWhiteSpace(format)
            || unreleased;

        List<AlbumTrackRow> rows;
        if (sharedRows.Count == 0 && !hasAttributeFilter)
        {
            // OwnRows already applied builtOnly, so no extra copy/filter pass is needed on the default call.
            rows = ownRows;
        }
        else if (!hasAttributeFilter)
        {
            // Both OwnRows and BuildAlbumRowsAsync already applied builtOnly.
            rows = new List<AlbumTrackRow>(ownRows.Count + sharedRows.Count);
            rows.AddRange(ownRows);
            rows.AddRange(sharedRows);
        }
        else
        {
            rows = new List<AlbumTrackRow>(ownRows.Count + sharedRows.Count);
            foreach (var r in ownRows)
            {
                if (Matches(r, builtOnly, artist, year, unreleased, genre, decade, format))
                    rows.Add(r);
            }
            foreach (var r in sharedRows)
            {
                if (Matches(r, builtOnly, artist, year, unreleased, genre, decade, format))
                    rows.Add(r);
            }
        }

        return (scope, AlbumProjection.Build(rows, merge));
    }

    private static async Task<(ILibraryScope Scope, List<AlbumTrackRow> OwnRows, List<AlbumTrackRow> SharedRows)> LoadVisibleRowsAsync(
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        bool builtOnly,
        bool unreleased,
        HttpContext? http,
        OwnLibraryCache? ownLibraries,
        CancellationToken ct)
    {
        var scope = await scopeResolver.ResolveAsync(db, ct);
        // Stamp: every Songs row of the caller, and whether they may see host paths.
        var library = await OwnLibraryCache.ReadAsync(ownLibraries, http, db, scope, ct);
        var ownRows = OwnRows(library, scope.Slices[0], builtOnly, unreleased);

        // Shared rows always withhold release classification (IsUnreleased == false), so when
        // unreleased is requested no shared row can match — skip loading shared slices completely.
        var sharedRows = unreleased
            ? []
            : await SharedSongProjection.BuildAlbumRowsAsync(db, scope, scope.Slices[0].GrantorUserId, builtOnly, ct);

        return (scope, ownRows, sharedRows);
    }

    /// <summary>
    /// The caller's own rows, ordered exactly as <c>GET /songs</c> orders them. That is part of the
    /// contract, not a detail: the projection's "first non-null" fields and the card's elected title
    /// and artist all read whichever row arrives first.
    /// </summary>
    private static List<AlbumTrackRow> OwnRows(OwnLibrary library, LibrarySlice self, bool builtOnly, bool unreleased)
    {
        var rows = new List<AlbumTrackRow>(library.Songs.Count);
        foreach (var song in library.Songs)
        {
            var s = song.Columns;
            if (builtOnly && !s.IsBuilt)
                continue;

            var isUnreleased = false;
            if (unreleased)
            {
                var warnings = SongsEndpoints.DeserializeWarnings(s.MatchWarnings);
                var classification = ReleaseClassifier
                    .Classify(s.IsUnreleased, s.EnrichmentStatus, s.MatchedBy, warnings, s.Isrc, s.SpotifyId, s.EveryProviderFoundNothing);
                isUnreleased = classification is ReleaseClassification.Unreleased
                    or ReleaseClassification.LikelyUnreleased;
            }
            rows.Add(new AlbumTrackRow(
                s.Id, s.FileName, self.ShowsHostDetails ? s.DestinationPath : null, s.Album, s.AlbumArtist, s.Artist, s.Artists,
                s.Title, s.TrackNumber, s.Year, s.DurationSeconds, s.FileSizeBytes,
                s.Genre, s.Label, s.CatalogNumber, s.Upc, s.ReleaseDate, s.MusicBrainzReleaseId,
                s.HasCoverArt, s.PlayCount, s.LikedAtUtc,
                IsAlbumFill: s.AcquisitionIntent == SongAcquisitionIntent.AlbumFill,
                IsBuilt: s.IsBuilt,
                IsUnreleased: isUnreleased,
                SpotifyAddedAtUtc: library.SaveDates.SaveDateFor(
                    s.Id, s.SpotifyId, library.SaveDates.LinkFor(s.Id)?.SpotifyAddedAtUtc),
                s.AcquiredAtUtc, s.LibraryBuiltAtUtc, s.IndexedAtUtc,
                s.Extension, s.Bitrate));
        }
        return rows;
    }

    /// <summary>
    /// The optional narrowing, applied to the songs before they are grouped rather than to the cards
    /// afterwards. That is what keeps a browse-filtered compilation card showing only the matching
    /// artist's tracks, which is how the library reads today.
    /// </summary>
    private static bool Matches(
        AlbumTrackRow row,
        bool builtOnly,
        string? artist,
        string? year,
        bool unreleased,
        string? genre,
        string? decade,
        string? format)
    {
        if (builtOnly && !row.IsBuilt) return false;
        if (unreleased && !row.IsUnreleased) return false;

        if (!string.IsNullOrWhiteSpace(artist) && !CreditedTo(row, artist)) return false;

        if (!string.IsNullOrWhiteSpace(year))
        {
            if (year.Equals("unknown", StringComparison.OrdinalIgnoreCase))
            {
                if (row.Year is not null) return false;
            }
            else if (int.TryParse(year, out var parsed) && row.Year != parsed)
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(genre) && !LibraryAttributes.HasGenre(row.Genre, genre))
            return false;

        if (!string.IsNullOrWhiteSpace(decade) && !LibraryAttributes.MatchesDecade(row.Year, decade))
            return false;

        if (!string.IsNullOrWhiteSpace(format) && !LibraryAttributes.MatchesFormat(row.Extension, format))
            return false;

        return true;
    }

    /// <summary>
    /// The artist label a song lists under, plus each discrete credited artist — so a multi-artist
    /// track is reachable from every name on it, not just the combined credit.
    /// </summary>
    private static bool CreditedTo(AlbumTrackRow row, string artist)
    {
        var label = row.AlbumArtist.TrimToNull() ?? row.Artist.TrimToNull() ?? AlbumProjection.UnknownArtist;
        if (string.Equals(label, artist, StringComparison.OrdinalIgnoreCase)) return true;

        var discrete = (row.Artists ?? string.Empty)
            .Split(';')
            .Select(n => n.Trim())
            .Where(n => n.Length > 0)
            .ToList();
        return discrete.Count > 0
            && discrete.Any(n => string.Equals(n, artist, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Queues a single canonical track the owner is missing. Same shape as an album-completion sweep
    /// item — including <see cref="WishlistItemOrigin.AlbumCompletion"/>, so the resulting song is
    /// stamped AlbumFill and stays out of "My music" until it's liked. This is the manual path: it works
    /// with the sweep switched off, which is how you'd try the feature the first time.
    /// </summary>
    internal static async Task<IResult> AcquireCanonicalTrack(
        int canonicalTrackId,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        JobManager jobManager,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct)
    {
        if (!options.Value.EnableWishlistDownloads)
            return Results.Conflict(new { message = "Downloads are disabled on this server." });

        var track = await db.CanonicalAlbumTracks
            .Include(t => t.CanonicalAlbum)
            .FirstOrDefaultAsync(t => t.Id == canonicalTrackId, ct);

        if (track is null)
            return Results.NotFound(new { message = $"Canonical track {canonicalTrackId} not found." });
        if (string.IsNullOrWhiteSpace(track.Title))
            return Results.UnprocessableEntity(new { message = "Canonical track has no title to search for." });

        var album = track.CanonicalAlbum;
        var ownerId = currentUser.UserId;
        var now = DateTime.UtcNow;

        // Idempotent: the sweep may already have queued (or tried and failed) this exact track.
        var titleKey = TitleNormalizer.NormalizeForSearch(track.Title);
        var existingTitles = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.OwnerUserId == ownerId && w.CanonicalAlbumId == album.Id)
            .Select(w => new { w.Id, w.Title, w.Status })
            .ToListAsync(ct);

        var match = existingTitles.FirstOrDefault(
            w => TitleNormalizer.NormalizeForSearch(w.Title) == titleKey);
        if (match is not null)
        {
            // A previous attempt that came up empty is worth retrying on an explicit request — that is
            // the difference between the sweep (which honours tombstones) and a person clicking.
            if (match.Status is WishlistItemStatus.Failed or WishlistItemStatus.NotFound)
            {
                var requeue = await db.WishlistItems.IgnoreQueryFilters().FirstAsync(w => w.Id == match.Id, ct);
                requeue.Requeue(now);
                await db.SaveChangesAsync(ct);
                var requeued = jobManager.TryStartJob(JobType.Download, out var requeueJobId, out _);
                return Results.Accepted(value: new
                {
                    wishlistItemId = requeue.Id,
                    requeued = true,
                    jobStarted = requeued,
                    jobId = requeued ? requeueJobId : (Guid?)null,
                });
            }

            return Results.Ok(new { wishlistItemId = match.Id, alreadyQueued = true, status = match.Status.ToString() });
        }

        var item = new WishlistItem
        {
            OwnerUserId = ownerId,
            WishlistSourceId = null,
            Origin = WishlistItemOrigin.AlbumCompletion,
            CanonicalAlbumId = album.Id,
            Title = track.Title!,
            Artist = album.DisplayArtist ?? string.Empty,
            Album = album.DisplayTitle,
            DurationMs = track.DurationMs ?? 0,
            AlbumArt = album.CoverArtUrl,
            SpotifyAddedAtUtc = null,
            Status = WishlistItemStatus.Pending,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync(ct);

        var jobStarted = jobManager.TryStartJob(JobType.Download, out var jobId, out _);
        return Results.Accepted(value: new
        {
            wishlistItemId = item.Id,
            jobStarted,
            jobId = jobStarted ? jobId : (Guid?)null,
        });
    }

    /// <summary>
    /// Everything the album detail page needs in one shot: the album's link status, its reconciled
    /// canonical tracklist (owned-annotated, so the UI can grey out missing tracks), and the latest
    /// AI reconciliation grade. The frontend fetches this once on navigation so the grade and
    /// missing-track info land together instead of popping in as two deferred requests.
    /// </summary>
    internal static async Task<IResult> GetAlbumDetail(
        string artist,
        string album,
        int? year,
        string? folder,
        MusicHoarderDbContext db,
        IOptions<MusicEnricherOptions> options,
        IOptionsMonitor<QualityGradingOptions> gradingOptions,
        CancellationToken ct,
        ICurrentUserAccessor? currentUser = null)
    {
        var artistKey = TitleNormalizer.NormalizeForSearch(artist);
        var albumKey = TitleNormalizer.NormalizeForSearch(album);
        if (artistKey.Length == 0 || albumKey.Length == 0)
            return Results.NotFound(new { message = "Album not specified." });

        if (currentUser?.User is { IsDemo: true } demo)
        {
            var artistLower = artist.ToLowerInvariant();
            var albumLower = album.ToLowerInvariant();
            var demoOwnsAlbum = await db.Songs.AnyAsync(s => s.OwnerUserId == demo.Id
                && s.DeletedAtUtc == null
                && s.NormalizedAlbumKey == albumKey
                && s.NormalizedArtistKey == artistKey
                && s.Album != null && s.Album.ToLower() == albumLower
                && ((s.AlbumArtist ?? s.Artist) ?? "").ToLower() == artistLower
                && (year == null || s.Year == year), ct);
            if (!demoOwnsAlbum)
                return Results.NotFound(new { message = "Album not found." });
        }

        // Resolve the canonical album once (with its tracks) — both the tracklist and the grade hang
        // off this single lookup, so there's no duplicate resolve.
        var canonical = await db.CanonicalAlbums
            .AsNoTracking()
            .Include(a => a.Tracks)
            .FirstOrDefaultAsync(a => a.ArtistKey == artistKey && a.AlbumKey == albumKey, ct);

        // Not linked yet: no canonical album means no tracklist and no grade. Report the state
        // (localOnly vs still-pending) so the UI can render its owned-only view explicitly.
        if (canonical is null || canonical.Status != CanonicalAlbumStatus.Fetched)
            return Results.Ok(new { status = DeriveStatus(canonical), tracklist = (object?)null, grade = new { graded = false } });

        // ── Reconciled tracklist, each canonical track annotated with the owned song (if any) ──
        // Owned songs must come from the same set the album page displays, or a canonical track can be
        // annotated with a song the page doesn't show — the UI then renders it as MISSING while the copy
        // the user actually sees drops to the unmatched "bonus" tail. Built albums group by destination
        // folder in the frontend, so when the caller passes that folder we scope to its direct children
        // (unbuilt duplicates and copies in other folders are invisible on the page and must not be
        // consumed by the matcher). Unbuilt albums fall back to the tag-based
        // (albumArtist ?? artist, album[, year]) grouping the frontend uses for them.
        List<OwnedTrackInfo> ownedSongs;
        var folderKey = string.IsNullOrWhiteSpace(folder) ? null : folder.TrimEnd('/');
        if (folderKey is not null)
        {
            var folderPrefix = folderKey + "/";
            ownedSongs = (await db.Songs
                    .AsNoTracking()
                    .Where(s => s.DeletedAtUtc == null
                        && s.DestinationPath != null && s.DestinationPath.StartsWith(folderPrefix))
                    .Select(s => new { s.Id, s.MusicBrainzId, s.DiscNumber, s.TrackNumber, s.Title, s.DestinationPath })
                    .ToListAsync(ct))
                // Direct children only — a nested album folder shares the prefix but is its own card.
                .Where(s => s.DestinationPath!.LastIndexOf('/') == folderKey.Length)
                .Select(s => new OwnedTrackInfo(s.Id, s.MusicBrainzId, s.DiscNumber, s.TrackNumber, s.Title))
                .ToList();
        }
        else
        {
            var artistLower = artist.ToLowerInvariant();
            var albumLower = album.ToLowerInvariant();
            var ownedQuery = db.Songs
                .AsNoTracking()
                .Where(s => s.DeletedAtUtc == null
                    && s.NormalizedAlbumKey == albumKey
                    && s.NormalizedArtistKey == artistKey
                    && s.Album != null && s.Album.ToLower() == albumLower
                    && ((s.AlbumArtist ?? s.Artist) ?? "").ToLower() == artistLower);
            if (year is not null)
                ownedQuery = ownedQuery.Where(s => s.Year == year);
            ownedSongs = await ownedQuery
                .Select(s => new OwnedTrackInfo(s.Id, s.MusicBrainzId, s.DiscNumber, s.TrackNumber, s.Title))
                .ToListAsync(ct);
        }

        var orderedTracks = canonical.Tracks
            .OrderBy(t => t.DiscNumber)
            .ThenBy(t => t.TrackNumber)
            .ToList();

        var matches = AlbumOwnedTrackMatcher.Match(orderedTracks, ownedSongs, options.Value.IdentityTitleThreshold);

        // Scoped to one folder but none of its owned tracks appear on the canonical album → this folder
        // is a different release that merely shares the album name (e.g. a bootleg). Report local-only so
        // the UI renders the owned tracks alone instead of greying in a canonical tracklist it isn't part of.
        if ((year is not null || folderKey is not null) && ownedSongs.Count > 0 && matches.Count == 0)
            return Results.Ok(new { status = "localOnly", tracklist = (object?)null, grade = new { graded = false } });

        var tracks = orderedTracks
            .Select(t => new
            {
                // Identifies the track for POST /api/albums/tracks/{id}/acquire.
                id = t.Id,
                discNumber = t.DiscNumber,
                trackNumber = t.TrackNumber,
                title = t.Title,
                durationMs = t.DurationMs,
                musicBrainzRecordingId = t.MusicBrainzRecordingId,
                corroboratingProviders = SplitProviders(t.CorroboratingProviders),
                corroborationCount = t.CorroborationCount,
                isContested = t.IsContested,
                ownedSongId = matches.TryGetValue(t.Id, out var songId) ? songId : (int?)null,
            })
            .ToList();

        var tracklist = new
        {
            status = "linked",
            artist = canonical.DisplayArtist,
            album = canonical.DisplayTitle,
            year = canonical.Year,
            coverArtUrl = canonical.CoverArtUrl,
            resolvedTrackCount = canonical.ResolvedTrackCount,
            trackCountContested = canonical.TrackCountContested,
            ownedCount = tracks.Count(t => t.ownedSongId is not null),
            totalCount = tracks.Count,
            sources = ParseSources(canonical.SourcesJson),
            tracks,
        };

        // ── Latest reconciliation grade for this album (read-only; never triggers an LLM call) ──
        var grade = await db.CanonicalAlbumQualityGrades
            .Where(g => g.CanonicalAlbumId == canonical.Id)
            .OrderByDescending(g => g.GradedAtUtc)
            .FirstOrDefaultAsync(ct);

        object gradePayload;
        if (grade is null)
        {
            gradePayload = new { graded = false };
        }
        else
        {
            var historyCount = await db.CanonicalAlbumQualityGrades.CountAsync(g => g.CanonicalAlbumId == canonical.Id, ct);
            gradePayload = new
            {
                graded = true,
                canonicalAlbumId = canonical.Id,
                score = grade.Score,
                verdict = grade.Verdict.ToString(),
                summary = grade.Summary,
                issues = GradingIssueJson.Parse(grade.IssuesJson),
                model = grade.Model,
                promptVersion = grade.PromptVersion,
                ownedTrackCount = grade.OwnedTrackCount,
                canonicalTrackCount = grade.CanonicalTrackCount,
                durationMs = grade.DurationMs,
                gradedAtUtc = grade.GradedAtUtc,
                isOutdated = GradeFreshness.IsAlbumGradeOutdated(grade.PromptVersion, grade.Model, gradingOptions.CurrentValue.Model),
                historyCount,
            };
        }

        return Results.Ok(new { status = "linked", tracklist, grade = gradePayload });
    }

    internal static async Task<IResult> GetCanonicalStatuses(
        CanonicalStatusRequest request,
        MusicHoarderDbContext db,
        CancellationToken ct)
    {
        var albums = request.Albums ?? [];
        if (albums.Count == 0)
            return Results.Ok(Array.Empty<object>());

        // Normalize each requested pair the same way storage does, so the lookup matches exactly.
        var keyed = albums
            .Select(a => (a.Artist, a.Album,
                ArtistKey: TitleNormalizer.NormalizeForSearch(a.Artist),
                AlbumKey: TitleNormalizer.NormalizeForSearch(a.Album)))
            .ToList();

        var artistKeys = keyed.Select(k => k.ArtistKey).Where(k => k.Length > 0).Distinct().ToList();
        var rows = await db.CanonicalAlbums
            .AsNoTracking()
            .Where(a => artistKeys.Contains(a.ArtistKey))
            .Select(a => new { a.Id, a.ArtistKey, a.AlbumKey, a.Status, a.SourcesJson })
            .ToListAsync(ct);
        var byKey = rows.ToDictionary(r => (r.ArtistKey, r.AlbumKey));

        // Latest reconciliation verdict per album (owner-filtered) so the grid can flag Wrong albums.
        var albumIds = rows.Select(r => r.Id).ToList();
        var grades = await db.CanonicalAlbumQualityGrades
            .AsNoTracking()
            .LatestPerAlbum()
            .Where(g => albumIds.Contains(g.CanonicalAlbumId))
            .Select(g => new { g.CanonicalAlbumId, g.Verdict })
            .ToListAsync(ct);
        var verdictByAlbum = grades.ToDictionary(g => g.CanonicalAlbumId, g => g.Verdict.ToString());

        var results = keyed.Select(k =>
        {
            byKey.TryGetValue((k.ArtistKey, k.AlbumKey), out var row);
            var status = row is null
                ? "pending"
                : row.Status switch
                {
                    CanonicalAlbumStatus.Fetched => "linked",
                    CanonicalAlbumStatus.NotFound => "localOnly",
                    _ => "pending",
                };
            return (object)new
            {
                artist = k.Artist,
                album = k.Album,
                status,
                providers = status == "linked" ? CanonicalAlbumSources.WinningProviderNames(row!.SourcesJson) : [],
                verdict = row is not null && verdictByAlbum.TryGetValue(row.Id, out var v) ? v : null,
            };
        }).ToArray();

        return Results.Ok(results);
    }

    /// <summary>
    /// Assembles the album's provenance timeline server-side (the inputs span five tables none of
    /// which the album page fetches raw). Per-track noise is rolled up: one event per enrichment
    /// provider ("matched x of y tracks"), one per write-event summary (via the History feed's
    /// <see cref="LibraryWriteRollUp.RollUp"/>), one per AI grade row. All grouping happens in memory
    /// after materializing (keeps the EF InMemory test provider happy and the queries trivial).
    /// </summary>
    internal static async Task<IResult> GetAlbumTimeline(
        string artist,
        string album,
        MusicHoarderDbContext db,
        CancellationToken ct)
    {
        var artistKey = TitleNormalizer.NormalizeForSearch(artist);
        var albumKey = TitleNormalizer.NormalizeForSearch(album);
        if (artistKey.Length == 0 || albumKey.Length == 0)
            return Results.NotFound(new { message = "Album not specified." });

        // Member songs resolved exactly like the tracklist endpoint: the frontend's
        // (albumArtist ?? artist, album) grouping. Owner-scoped via the EF global query filter.
        var artistLower = artist.ToLowerInvariant();
        var albumLower = album.ToLowerInvariant();
        var members = await db.Songs
            .AsNoTracking()
            .Where(s => s.DeletedAtUtc == null
                && s.NormalizedAlbumKey == albumKey
                && s.NormalizedArtistKey == artistKey
                && s.Album != null && s.Album.ToLower() == albumLower
                && ((s.AlbumArtist ?? s.Artist) ?? "").ToLower() == artistLower)
            .Select(s => new MemberSong(s.Id, s.Title, s.IndexedAtUtc, s.LibraryBuiltAtUtc, s.ManuallyApprovedAtUtc, s.DestinationPath))
            .ToListAsync(ct);

        if (members.Count == 0)
            return Results.NotFound(new { message = "Album not found." });

        var memberIds = members.Select(m => m.Id).ToList();
        var trackCount = members.Count;
        var events = new List<AlbumTimelineEvent>
        {
            new(
                Key: "discovered",
                TimeUtc: members.Min(m => m.IndexedAtUtc),
                Stage: "SCAN",
                Tint: "neutral",
                Provider: null,
                Pct: null,
                Description: $"Discovered {Plural(trackCount, "track")} in source",
                MatchedCount: null,
                TotalCount: trackCount,
                FirstAtUtc: members.Min(m => m.IndexedAtUtc),
                LastAtUtc: members.Max(m => m.IndexedAtUtc)),
        };

        // One rollup event per enrichment provider that touched any member track.
        var attempts = await db.SongProviderAttempts
            .AsNoTracking()
            .Where(a => memberIds.Contains(a.SongId))
            .Select(a => new { a.SongId, a.Provider, a.Status, a.AttemptedAtUtc })
            .ToListAsync(ct);
        foreach (var group in attempts.GroupBy(a => a.Provider))
        {
            var matched = group.Where(a => a.Status == ProviderAttemptStatus.Matched)
                .Select(a => a.SongId).Distinct().Count();
            events.Add(new AlbumTimelineEvent(
                Key: $"provider:{group.Key}",
                TimeUtc: group.Max(a => a.AttemptedAtUtc),
                Stage: "METADATA",
                Tint: matched == trackCount ? "ok" : matched > 0 ? "warn" : "neutral",
                Provider: group.Key.ToString(),
                Pct: null,
                Description: $"Matched {matched} of {Plural(trackCount, "track")}",
                MatchedCount: matched,
                TotalCount: trackCount,
                FirstAtUtc: group.Min(a => a.AttemptedAtUtc),
                LastAtUtc: group.Max(a => a.AttemptedAtUtc)));
        }

        // Canonical album resolution — NotFound/Failed are provenance too, so no Fetched filter.
        var canonical = await db.CanonicalAlbums
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.ArtistKey == artistKey && a.AlbumKey == albumKey, ct);
        if (canonical?.FetchedAtUtc is { } fetchedAt)
        {
            events.Add(canonical.Status switch
            {
                CanonicalAlbumStatus.Fetched => new AlbumTimelineEvent(
                    Key: "canonical",
                    TimeUtc: fetchedAt,
                    Stage: "CANONICAL",
                    Tint: canonical.TrackCountContested ? "warn" : "ok",
                    Provider: null,
                    Pct: null,
                    Description: DescribeCanonical(canonical),
                    MatchedCount: null,
                    TotalCount: canonical.ResolvedTrackCount,
                    FirstAtUtc: null,
                    LastAtUtc: null),
                CanonicalAlbumStatus.Failed => new AlbumTimelineEvent(
                    "canonical", fetchedAt, "CANONICAL", "err", null, null,
                    "Canonical album fetch failed", null, null, null, null),
                _ => new AlbumTimelineEvent(
                    "canonical", fetchedAt, "CANONICAL", "neutral", null, null,
                    "No matching album found on any provider", null, null, null, null),
            });

            // Every grade row is one event (re-grades insert new rows, so this is the grade history).
            var grades = await db.CanonicalAlbumQualityGrades
                .AsNoTracking()
                .Where(g => g.CanonicalAlbumId == canonical.Id)
                .ToListAsync(ct);
            foreach (var grade in grades.OrderBy(g => g.GradedAtUtc))
            {
                events.Add(new AlbumTimelineEvent(
                    Key: $"grade:{grade.Id}",
                    TimeUtc: grade.GradedAtUtc,
                    Stage: "AI GRADE",
                    Tint: grade.Verdict switch
                    {
                        SongQualityVerdict.Wrong => "err",
                        SongQualityVerdict.Questionable => "warn",
                        SongQualityVerdict.Ungradeable => "neutral",
                        _ => "ok",
                    },
                    Provider: grade.Model,
                    Pct: grade.Score,
                    Description: string.IsNullOrWhiteSpace(grade.Summary)
                        ? $"Match graded {grade.Verdict}"
                        : $"Match graded {grade.Verdict} — {grade.Summary}",
                    MatchedCount: null,
                    TotalCount: null,
                    FirstAtUtc: null,
                    LastAtUtc: null));
            }
        }

        // Manual approvals, aggregated.
        var approved = members.Where(m => m.ManuallyApprovedAtUtc is not null).ToList();
        if (approved.Count > 0)
        {
            events.Add(new AlbumTimelineEvent(
                Key: "approved",
                TimeUtc: approved.Max(m => m.ManuallyApprovedAtUtc!.Value),
                Stage: "APPROVED",
                Tint: "ok",
                Provider: null,
                Pct: null,
                Description: $"{approved.Count} of {Plural(trackCount, "track")} manually approved",
                MatchedCount: approved.Count,
                TotalCount: trackCount,
                FirstAtUtc: approved.Min(m => m.ManuallyApprovedAtUtc!.Value),
                LastAtUtc: approved.Max(m => m.ManuallyApprovedAtUtc!.Value)));
        }

        // First build. Write events only capture changed fields, so a clean first build can have
        // few/no LibraryWriteEvent rows — this synthetic event marks the album landing on disk.
        var built = members.Where(m => m.LibraryBuiltAtUtc is not null).ToList();
        if (built.Count > 0)
        {
            events.Add(new AlbumTimelineEvent(
                Key: "built",
                TimeUtc: built.Min(m => m.LibraryBuiltAtUtc!.Value),
                Stage: "WRITE",
                Tint: "ok",
                Provider: null,
                Pct: null,
                Description: $"{built.Count} of {Plural(trackCount, "track")} written to destination",
                MatchedCount: built.Count,
                TotalCount: trackCount,
                FirstAtUtc: built.Min(m => m.LibraryBuiltAtUtc!.Value),
                LastAtUtc: built.Max(m => m.LibraryBuiltAtUtc!.Value)));
        }

        // Destination writes (re-tags, consolidations, renames, covers), filtered by member ids +
        // destination folders rather than name equality so events survive album/artist renames.
        var albumFolders = members
            .Select(m => m.DestinationPath is null ? null : Path.GetDirectoryName(m.DestinationPath))
            .Where(f => !string.IsNullOrEmpty(f))
            .Distinct()
            .ToList();
        var writeEvents = await db.LibraryWriteEvents
            .AsNoTracking()
            .Where(e => (e.SongId != null && memberIds.Contains(e.SongId.Value))
                || (e.Kind == LibraryWriteEventKind.AlbumCoverWritten && e.AlbumFolder != null && albumFolders.Contains(e.AlbumFolder)))
            .ToListAsync(ct);
        if (writeEvents.Count > 0)
        {
            var titleById = members.ToDictionary(m => m.Id, m => m.Title);
            foreach (var summary in LibraryWriteRollUp.RollUp(writeEvents, titleById))
            {
                var (stage, tint) = summary.Kind switch
                {
                    "consolidation" => ("CONSOLIDATE", "ok"),
                    "artist-rename" => ("RENAME", "ok"),
                    "year-correction" => ("YEAR FIX", "ok"),
                    "cover" => ("COVER", "info"),
                    _ => ("WRITE", "ok"),
                };
                events.Add(new AlbumTimelineEvent(
                    Key: $"write:{summary.Id}",
                    TimeUtc: summary.LatestWrittenAtUtc,
                    Stage: stage,
                    Tint: tint,
                    Provider: null,
                    Pct: null,
                    Description: summary.Headline,
                    MatchedCount: summary.TrackCount,
                    TotalCount: trackCount,
                    FirstAtUtc: summary.Changes.Min(c => c.WrittenAtUtc),
                    LastAtUtc: summary.LatestWrittenAtUtc));
            }
        }

        // External cover fetch failures (success leaves no row — the cover.* file is the marker).
        // Upgrade cooldowns are excluded: those folders already have a cover on disk.
        var coverFailures = await db.AlbumCoverFetchAttempts
            .AsNoTracking()
            .Where(a => albumFolders.Contains(a.AlbumFolder)
                && (a.Status == AlbumCoverFetchStatus.NotFound || a.Status == AlbumCoverFetchStatus.Failed))
            .ToListAsync(ct);
        foreach (var failure in coverFailures)
        {
            events.Add(new AlbumTimelineEvent(
                Key: $"cover-fetch:{failure.Id}",
                TimeUtc: failure.LastAttemptAtUtc,
                Stage: "COVER",
                Tint: "warn",
                Provider: null,
                Pct: null,
                Description: failure.Status == AlbumCoverFetchStatus.NotFound
                    ? $"No external cover art found after {Plural(failure.AttemptCount, "attempt")}"
                    : $"External cover art fetch failed after {Plural(failure.AttemptCount, "attempt")}",
                MatchedCount: null,
                TotalCount: null,
                FirstAtUtc: null,
                LastAtUtc: null));
        }

        return Results.Ok(new AlbumTimelineResponse(
            trackCount,
            events.OrderBy(e => e.TimeUtc).ThenBy(e => e.Key).ToList()));
    }

    private static string DescribeCanonical(CanonicalAlbum canonical)
    {
        var winners = CanonicalAlbumSources.WinningProviderNames(canonical.SourcesJson);
        var description = $"Canonical album resolved · {Plural(canonical.ResolvedTrackCount, "track")}";
        if (winners.Length > 0)
            description += $" · from {string.Join(", ", winners)}";
        if (canonical.TrackCountContested)
            description += " · track count contested";
        return description;
    }

    private static string Plural(int count, string noun) => $"{count} {noun}{(count == 1 ? "" : "s")}";

    private sealed record MemberSong(
        int Id,
        string? Title,
        DateTime IndexedAtUtc,
        DateTime? LibraryBuiltAtUtc,
        DateTime? ManuallyApprovedAtUtc,
        string? DestinationPath);

    /// <summary>linked = Fetched, localOnly = NotFound, pending = no row / Pending / Failed.</summary>
    private static string DeriveStatus(CanonicalAlbum? row) => row?.Status switch
    {
        CanonicalAlbumStatus.Fetched => "linked",
        CanonicalAlbumStatus.NotFound => "localOnly",
        _ => "pending",
    };

    public sealed record CanonicalStatusRequest(List<AlbumIdentity>? Albums);
    public sealed record AlbumIdentity(string Artist, string Album);

    private static string[] SplitProviders(string? csv)
        => string.IsNullOrWhiteSpace(csv) ? [] : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static object[] ParseSources(string? json) =>
        CanonicalAlbumSources.Parse(json)
            .Select(s => (object)new
            {
                provider = s.Provider.ToString(),
                albumId = s.AlbumId,
                trackCount = s.TrackCount,
                inWinningCluster = s.InWinningCluster,
            })
            .ToArray();

    internal static async Task<IResult> UpdateAlbumMetadata(
        UpdateAlbumMetadataRequest request,
        MusicHoarderDbContext db,
        CancellationToken ct = default)
    {
        if (request.SongIds is null || request.SongIds.Count == 0)
            return Results.BadRequest(new { message = "At least one song id is required." });

        if (request.SongIds.Any(id => id <= 0))
            return Results.BadRequest(new { message = "Song ids must be positive integers." });

        if (request.Year is <= 0)
            return Results.BadRequest(new { message = "Year must be a positive integer." });

        if (request.ClearYear && request.Year.HasValue)
            return Results.BadRequest(new { message = "Cannot set both year and clearYear." });

        var distinctIds = request.SongIds.Distinct().ToList();

        async Task<IResult> ExecuteAsync()
        {
            var songs = await db.Songs
                .Where(s => distinctIds.Contains(s.Id))
                .ToListAsync(ct);

            if (songs.Count != distinctIds.Count)
            {
                var foundIds = songs.Select(s => s.Id).ToHashSet();
                var missingIds = distinctIds.Where(id => !foundIds.Contains(id)).ToList();
                return Results.NotFound(new
                {
                    message = $"Song(s) not found: {string.Join(", ", missingIds)}.",
                });
            }

            if (songs.Any(s => !LibraryOwner.Owns(s.OwnerUserId)))
            {
                return Results.Json(
                    new { error = RouteHandlerBuilderExtensions.AdminRequired },
                    statusCode: StatusCodes.Status403Forbidden);
            }

            if (songs.Any(s => s.IsDeleted))
                return Results.UnprocessableEntity(new { message = "Cannot edit a deleted song." });

            var songsById = songs.ToDictionary(s => s.Id);
            var orderedSongs = distinctIds.Select(id => songsById[id]).ToList();

            foreach (var song in orderedSongs)
            {
                song.CaptureOriginalMetadata();

                if (request.Artist is not null)
                {
                    var artist = NormalizeOptionalTag(request.Artist);
                    if (!string.Equals(artist, song.Artist, StringComparison.Ordinal))
                    {
                        song.Artist = artist;
                        // The ARTISTS tag is written from this list, so the old names would live on in players
                        // that read it. Not cleared: the credit healer refills an empty list from the old match.
                        song.Artists = artist;
                        song.ArtistMusicBrainzIds = null;
                    }
                }
                if (request.AlbumArtist is not null)
                    song.AlbumArtist = NormalizeOptionalTag(request.AlbumArtist);
                if (request.Album is not null)
                    song.Album = NormalizeOptionalTag(request.Album);
                if (request.ClearYear)
                    song.Year = null;
                else if (request.Year.HasValue)
                    song.Year = request.Year.Value;
                if (request.Genre is not null)
                    song.Genre = NormalizeOptionalTag(request.Genre);

                if (song.EnrichmentStatus != EnrichmentStatus.Matched)
                {
                    song.EnrichmentStatus = EnrichmentStatus.Matched;
                    song.EnrichmentError = null;
                    song.ResetLibraryBuild();
                }
                song.LockManualApproval();
            }

            await db.SaveChangesAsync(ct);

            return Results.Ok(new
            {
                UpdatedCount = orderedSongs.Count,
                Songs = orderedSongs.Select(song => new
                {
                    song.Id,
                    song.FileName,
                    song.Title,
                    song.Artist,
                    song.AlbumArtist,
                    song.Album,
                    song.Year,
                    song.TrackNumber,
                    song.DiscNumber,
                    song.Genre,
                    song.EnrichmentStatus,
                    song.LibraryBuildStatus,
                    song.IsManuallyApproved,
                    song.ManuallyApprovedAtUtc,
                    song.HasCoverArt,
                    CoverVersion = song.HasCoverArt
                        ? CoverVersionStamp.ForSong(
                            song.Id, song.LastModifiedUtc, song.LibraryBuiltAtUtc, song.HasCoverArt,
                            song.DestinationPath, song.SourcePath, song.CoverUpdatedAtUtc)
                        : null,
                }).ToList(),
            });
        }

        if (db.Database.IsRelational())
        {
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var result = await ExecuteAsync();
                if (result is IStatusCodeHttpResult { StatusCode: StatusCodes.Status200OK })
                    await tx.CommitAsync(ct);
                return result;
            });
        }

        return await ExecuteAsync();
    }

    internal static async Task<IResult> UploadAlbumCover(
        HttpRequest httpRequest,
        MusicHoarderDbContext db,
        IAlbumCoverWriter coverWriter,
        IFileSystem fileSystem,
        CancellationToken ct = default)
    {
        if (httpRequest.ContentLength is > SongsEndpoints.MaxCoverUploadBytes + 1024 * 64)
            return Results.Json(
                new { message = "Cover image must be 10 MB or smaller." },
                statusCode: StatusCodes.Status413PayloadTooLarge);

        var bodySizeFeature = httpRequest.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySizeFeature is { IsReadOnly: false })
            bodySizeFeature.MaxRequestBodySize = SongsEndpoints.MaxCoverUploadBytes + 1024 * 64;
        if (!httpRequest.HasFormContentType)
            return Results.BadRequest(new { message = "Expected multipart/form-data upload." });

        IFormCollection form;
        try
        {
            if (httpRequest.HttpContext.Features.Get<IFormFeature>()?.Form is null)
            {
                httpRequest.HttpContext.Features.Set<IFormFeature>(new FormFeature(httpRequest, new FormOptions
                {
                    MultipartBodyLengthLimit = SongsEndpoints.MaxCoverUploadBytes + 1024 * 64,
                }));
            }
            form = await httpRequest.ReadFormAsync(ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
        {
            return Results.Json(
                new { message = "Cover image is too large or malformed." },
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        if (!TryParseSongIds(form["songIds"], out var distinctIds))
            return Results.BadRequest(new { message = "At least one valid positive song id is required." });

        var file = form.Files.GetFile("file") ?? (form.Files.Count > 0 ? form.Files[0] : null);
        if (file is null || file.Length == 0)
            return Results.BadRequest(new { message = "Cover image file is required." });

        if (file.Length > SongsEndpoints.MaxCoverUploadBytes)
            return Results.Json(
                new { message = "Cover image must be 10 MB or smaller." },
                statusCode: StatusCodes.Status413PayloadTooLarge);

        byte[] bytes;
        await using (var stream = file.OpenReadStream())
        using (var ms = new MemoryStream((int)Math.Min(file.Length, SongsEndpoints.MaxCoverUploadBytes)))
        {
            var buffer = new byte[81920];
            int totalRead = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                totalRead += read;
                if (totalRead > SongsEndpoints.MaxCoverUploadBytes)
                {
                    return Results.Json(
                        new { message = "Cover image must be 10 MB or smaller." },
                        statusCode: StatusCodes.Status413PayloadTooLarge);
                }
                ms.Write(buffer, 0, read);
            }
            bytes = ms.ToArray();
        }

        if (bytes.Length == 0)
            return Results.BadRequest(new { message = "Cover image file is empty." });

        var contentType = CoverArtResolver.SniffImageMime(bytes);
        if (contentType is null)
            return Results.BadRequest(new { message = "Unsupported image format. Upload a JPEG, PNG, WebP, GIF, or BMP image." });

        var songs = await db.Songs
            .Where(s => distinctIds.Contains(s.Id))
            .ToListAsync(ct);

        if (songs.Count != distinctIds.Count)
        {
            var foundIds = songs.Select(s => s.Id).ToHashSet();
            var missingIds = distinctIds.Where(id => !foundIds.Contains(id)).ToList();
            return Results.NotFound(new
            {
                message = $"Song(s) not found: {string.Join(", ", missingIds)}.",
            });
        }

        if (songs.Any(s => !LibraryOwner.Owns(s.OwnerUserId)))
        {
            return Results.Json(
                new { error = RouteHandlerBuilderExtensions.AdminRequired },
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (songs.Any(s => s.IsDeleted))
            return Results.UnprocessableEntity(new { message = "Cannot update cover for a deleted song." });

        var songsByFolder = new Dictionary<string, SongMetadata>(StringComparer.Ordinal);
        foreach (var song in songs)
        {
            if (string.IsNullOrWhiteSpace(song.DestinationPath))
                continue;
            var dir = fileSystem.Path.GetDirectoryName(song.DestinationPath);
            if (string.IsNullOrWhiteSpace(dir))
                continue;
            songsByFolder.TryAdd(dir, song);
        }

        if (songsByFolder.Count == 0)
            return Results.UnprocessableEntity(new { message = "Album has no destination folder yet. Build the library before uploading custom cover art." });

        var writtenFolders = new List<string>();
        foreach (var folder in songsByFolder.Keys)
        {
            var writeResult = await coverWriter.WriteCustomCover(folder, bytes, contentType, ct);
            if (writeResult.Written)
                writtenFolders.Add(folder);
        }

        if (writtenFolders.Count == 0)
            return Results.UnprocessableEntity(new { message = "Destination folder does not exist on disk." });

        var separator = fileSystem.Path.DirectorySeparatorChar;
        var runId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        foreach (var folder in writtenFolders)
        {
            await DestinationCoverFlagger.FlagFolderAsync(db, folder, separator, ct);

            var staleAttempt = await db.AlbumCoverFetchAttempts
                .FirstOrDefaultAsync(a => a.AlbumFolder == folder, ct);
            if (staleAttempt is not null)
                db.AlbumCoverFetchAttempts.Remove(staleAttempt);

            var representative = songsByFolder[folder];
            db.LibraryWriteEvents.Add(new LibraryWriteEvent
            {
                OwnerUserId = representative.OwnerUserId,
                RunId = runId,
                SongId = representative.Id,
                Kind = LibraryWriteEventKind.AlbumCoverWritten,
                WrittenAtUtc = now,
                AlbumFolder = folder,
                AlbumArtist = representative.AlbumArtist,
                Album = representative.Album,
                FieldName = "Cover",
                NewValue = "manual",
            });
        }

        await db.SaveChangesAsync(ct);

        var prefixes = writtenFolders
            .Select(f => f.EndsWith(separator) ? f : f + separator)
            .ToList();

        var affectedSongs = await db.Songs
            .IgnoreQueryFilters()
            .OnlyLibraryOwner()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && s.DestinationPath != null)
            .ToListAsync(ct);

        var updatedTracks = affectedSongs
            .Where(s => prefixes.Any(p => s.DestinationPath!.StartsWith(p, StringComparison.Ordinal)))
            .OrderBy(s => s.Id)
            .Select(s => new
            {
                s.Id,
                s.HasCoverArt,
                s.CoverUpdatedAtUtc,
                CoverVersion = CoverVersionStamp.ForSong(
                    s.Id, s.LastModifiedUtc, s.LibraryBuiltAtUtc, s.HasCoverArt,
                    s.DestinationPath, s.SourcePath, s.CoverUpdatedAtUtc),
            })
            .ToList();

        return Results.Ok(new
        {
            FoldersUpdated = writtenFolders.Count,
            ContentType = contentType,
            Songs = updatedTracks,
        });
    }

    private static bool TryParseSongIds(
        Microsoft.Extensions.Primitives.StringValues rawValues,
        out List<int> distinctIds)
    {
        distinctIds = [];
        if (rawValues.Count == 0)
            return false;

        var seen = new HashSet<int>();
        foreach (var raw in rawValues)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!int.TryParse(part, out var id) || id <= 0)
                {
                    distinctIds.Clear();
                    return false;
                }
                if (seen.Add(id))
                    distinctIds.Add(id);
            }
        }

        return distinctIds.Count > 0;
    }

    private static string? NormalizeOptionalTag(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}

/// <summary>
/// One event on the album provenance timeline. <see cref="Stage"/>/<see cref="Tint"/> mirror the
/// track timeline's vocabulary so the frontend reuses the same rendering; rollup events carry the
/// x/y counts and first/last span instead of per-track detail.
/// </summary>
public record AlbumTimelineEvent(
    string Key,
    DateTime TimeUtc,
    string Stage,
    string Tint,
    string? Provider,
    int? Pct,
    string Description,
    int? MatchedCount,
    int? TotalCount,
    DateTime? FirstAtUtc,
    DateTime? LastAtUtc);

public record AlbumTimelineResponse(int TrackCount, IReadOnlyList<AlbumTimelineEvent> Events);
