using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Downloads;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// MusicHoarder's own playlists (<see cref="Playlist"/>): the ones made here, and one per collected
/// Spotify / Deezer / YouTube playlist, to which songs can be added here too.
///
/// <para>
/// Open to every signed-in account, members included — a playlist is personal listening state, like
/// a like. Rows are filtered to their owner, so another account's playlist id is a 404; every song id
/// written is first checked against what the caller may read (<see cref="ILibraryScopeResolver"/>),
/// and every read checks them again, so a revoked grant empties a member's playlist of those songs.
/// Writes are allowlisted one by one in <c>MemberWriteGuardMiddleware</c>; the demo account stays
/// read-only.
/// </para>
///
/// <para>
/// Like <c>/api/albums</c> and <c>/api/radio</c>, a playlist carries song ids, which both clients
/// join against the <c>GET /songs</c> list they already hold.
/// </para>
/// </summary>
public static class PlaylistsEndpoints
{
    /// <summary>At most this many songs per request — a whole album fits, a whole library does not.</summary>
    internal const int MaxSongsPerRequest = 1000;

    internal const int MaxNameLength = 200;

    internal const int MaxDescriptionLength = 500;

    internal const int MaxCoverUploadBytes = 10 * 1024 * 1024;

    public static IEndpointRouteBuilder MapPlaylistsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/playlists").WithTags("Playlists");

        group.MapGet("", ListPlaylists)
            .WithName("ListPlaylists")
            .WithSummary("The caller's playlists — made here, and one per collected Spotify/Deezer/YouTube playlist — each with its playable song ids in order.");
        group.MapPost("", CreatePlaylist)
            .WithName("CreatePlaylist")
            .WithSummary("Make a playlist, optionally with its first songs.");
        group.MapPost("/smart", CreateSmartPlaylist)
            .WithName("CreateSmartPlaylist")
            .WithSummary("Create a smart playlist backed by a validated JSON rule tree.");
        group.MapPost("/smart/preview", PreviewSmartPlaylist)
            .WithName("PreviewSmartPlaylist")
            .WithSummary("Validate and preview matching tracks for a smart playlist rule tree without saving.");
        group.MapPut("/{id:int}/rules", UpdateSmartPlaylistRules)
            .WithName("UpdateSmartPlaylistRules")
            .WithSummary("Update the rule tree (and optionally name) of an existing smart playlist.");
        group.MapPost("/import/preview", PreviewImport)
            .DisableAntiforgery()
            .WithName("PreviewPlaylistImport")
            .WithSummary("Read an uploaded list (.json from a Spotify data export, .csv, .m3u or .m3u8) and preview what importing it would do. Writes nothing.");
        group.MapPost("/import", ImportPlaylist)
            .DisableAntiforgery()
            .WithName("ImportPlaylist")
            .WithSummary("Import an uploaded list: make its playlists and, with request=true, ask for the songs the caller is missing.");
        group.MapGet("/{id:int}", GetPlaylist)
            .WithName("GetPlaylist")
            .WithSummary("One playlist with its playable song ids in order.");
        group.MapGet("/{id:int}/download", DownloadPlaylistZip)
            .WithName("DownloadPlaylistZip")
            .WithSummary("Download a playlist's playable tracks as a streaming uncompressed ZIP archive.");
        group.MapGet("/{id:int}/export", ExportPlaylistFile)
            .WithName("ExportPlaylistFile")
            .WithSummary("Export a playlist as a UTF-8 .m3u8 or .csv file.");
        group.MapPatch("/{id:int}", UpdatePlaylist)
            .WithName("UpdatePlaylist")
            .WithSummary("Rename a playlist, edit its description, or switch its export to the library's playlists folder.");
        group.MapDelete("/{id:int}", DeletePlaylist)
            .WithName("DeletePlaylist")
            .WithSummary("Delete a playlist made here (and its exported file).");
        group.MapGet("/{id:int}/cover", GetPlaylistCover)
            .WithName("GetPlaylistCover")
            .WithSummary("Serve a playlist's custom cover image.");
        group.MapPut("/{id:int}/cover", UploadPlaylistCover)
            .DisableAntiforgery()
            .WithName("UploadPlaylistCover")
            .WithSummary("Upload or replace a custom cover image for a playlist.");
        group.MapDelete("/{id:int}/cover", DeletePlaylistCover)
            .WithName("DeletePlaylistCover")
            .WithSummary("Remove a playlist's custom cover image.");
        group.MapPost("/{id:int}/songs", AddSongs)
            .WithName("AddPlaylistSongs")
            .WithSummary("Add songs to the end of a playlist; songs already on it are skipped.");
        group.MapPut("/{id:int}/songs", ReorderSongs)
            .WithName("ReorderPlaylistSongs")
            .WithSummary("Reorder the songs added in MusicHoarder (a synced playlist's own tracks keep the remote order).");
        group.MapDelete("/{id:int}/songs/{songId:int}", RemoveSong)
            .WithName("RemovePlaylistSong")
            .WithSummary("Remove a song from a playlist made or imported here, or one added here from a synced playlist.");
        group.MapPost("/{id:int}/songs/remove", RemoveSongs)
            .WithName("RemovePlaylistSongs")
            .WithSummary("Remove multiple songs from a playlist in one transaction; remote synced tracks are skipped.");
        group.MapGet("/{id:int}/collaborators", ListCollaborators)
            .WithName("ListPlaylistCollaborators")
            .WithSummary("List the owner, collaborators, and (for owners) eligible server accounts for a playlist.");
        group.MapPost("/{id:int}/collaborators", AddCollaborator)
            .WithName("AddPlaylistCollaborator")
            .WithSummary("Invite a server account to collaborate on a native or imported playlist as Viewer or Editor.");
        group.MapPatch("/{id:int}/collaborators/{userId:guid}", UpdateCollaboratorRole)
            .WithName("UpdatePlaylistCollaboratorRole")
            .WithSummary("Change an existing collaborator's role between Viewer and Editor.");
        group.MapDelete("/{id:int}/collaborators/{userId:guid}", RemoveCollaborator)
            .WithName("RemovePlaylistCollaborator")
            .WithSummary("Revoke a collaborator's access to a playlist (owner-only).");
        group.MapDelete("/{id:int}/collaborators/me", LeavePlaylist)
            .WithName("LeavePlaylist")
            .WithSummary("Leave a shared playlist as a collaborator.");

        return app;
    }

    public sealed record CreatePlaylistRequest(string? Name, int[]? SongIds, string? Description = null);

    public sealed record CreateSmartPlaylistRequest(string? Name, SmartPlaylistRules? Rules, bool? ExportToLibrary = null);

    public sealed record UpdateSmartPlaylistRulesRequest(string? Name, SmartPlaylistRules? Rules);

    public sealed record PreviewSmartPlaylistRequest(SmartPlaylistRules? Rules);

    public sealed record SmartPlaylistPreviewTrackDto(
        int SongId,
        string Title,
        string Artist,
        string? Album,
        string? Genre,
        int? Year,
        int? DurationSeconds);

    public sealed record SmartPlaylistPreviewResponse(
        int MatchCount,
        IReadOnlyList<SmartPlaylistPreviewTrackDto> SampleTracks);

    public sealed record UpdatePlaylistRequest(string? Name, bool? ExportToLibrary, string? Description = null);

    public sealed record PlaylistSongsRequest(int[]? SongIds);

    public sealed record PlaylistImportMatchedTrackDto(
        int SongId,
        string Title,
        string Artist,
        string? Album,
        int? DurationSeconds,
        string MatchReason,
        int SourceIndex);

    public sealed record PlaylistImportUnmatchedEntryDto(
        int SourceIndex,
        string DisplayText,
        string RawLocation);

    /// <param name="SuggestedName">The name for the one playlist the file makes; null when it names its own or makes none.</param>
    /// <param name="Playlists">The playlists the file names.</param>
    /// <param name="Matched">The first <see cref="MaxPreviewRows"/> songs the library has, of <paramref name="MatchedCount"/>.</param>
    /// <param name="Unmatched">The first <see cref="MaxPreviewRows"/> songs it has not, of <paramref name="UnmatchedCount"/>.</param>
    /// <param name="CanRequest">Whether this account can ask for the missing songs here.</param>
    /// <param name="RequestCount">Songs an import would ask for now.</param>
    /// <param name="LeftOutCount">Songs the request quota would leave for a later import.</param>
    public sealed record PlaylistImportPreviewResponse(
        string? SuggestedName,
        string FileName,
        int TotalEntries,
        int DuplicateCount,
        int SkippedCount,
        IReadOnlyList<PlaylistImportListDto> Playlists,
        IReadOnlyList<PlaylistImportMatchedTrackDto> Matched,
        int MatchedCount,
        IReadOnlyList<PlaylistImportUnmatchedEntryDto> Unmatched,
        int UnmatchedCount,
        bool CanRequest,
        int RequestCount,
        int AlreadyRequestedCount,
        int LeftOutCount);

    public sealed record PlaylistImportListDto(string Name, int TrackCount, int MatchedCount);

    public sealed record PlaylistImportResponse(
        IReadOnlyList<int> PlaylistIds, int CreatedPlaylists, int InLibrary, int Requested, int AlreadyRequested, int LeftOut);

    /// <param name="Type"><c>spotifyLiked</c>, <c>spotifyPlaylist</c>, <c>deezer</c>, <c>youtube</c> or <c>imported</c>.</param>
    public sealed record PlaylistSourceDto(
        int Id, string Type, string Name, string? ImageUrl, string? Url, bool AutoSync, DateTime? LastSyncedAtUtc);

    public sealed record PlaylistCollaboratorDto(Guid UserId, string DisplayName, string Role, DateTime AddedAtUtc);

    public sealed record PlaylistTrackContributorDto(Guid UserId, string DisplayName);

    public sealed record PlaylistCollaboratorAccountDto(Guid UserId, string DisplayName);

    public sealed record PlaylistCollaboratorsResponse(
        PlaylistCollaboratorAccountDto Owner,
        IReadOnlyList<PlaylistCollaboratorDto> Collaborators,
        IReadOnlyList<PlaylistCollaboratorAccountDto> EligibleUsers);

    public sealed record AddPlaylistCollaboratorRequest(Guid? UserId = null, string? Role = null, string? Identifier = null);

    public sealed record UpdatePlaylistCollaboratorRoleRequest(string? Role);

    /// <param name="SongIds">What plays, in order: a synced playlist's tracks, then the ones added here.</param>
    /// <param name="AddedSongIds">The songs added in MusicHoarder — the ones that can be removed or reordered here.</param>
    /// <param name="MissingCount">A synced playlist's tracks that are not in the library yet.</param>
    public sealed record PlaylistDto(
        int Id,
        string Name,
        string? Description,
        string? CoverUrl,
        PlaylistSourceDto? Source,
        IReadOnlyList<int> SongIds,
        IReadOnlyList<int> AddedSongIds,
        int MissingCount,
        bool ExportToLibrary,
        DateTime? ExportedAtUtc,
        DateTime CreatedAtUtc,
        DateTime UpdatedAtUtc,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsSmart = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SmartPlaylistRules? SmartRules = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Role = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OwnerDisplayName = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<PlaylistCollaboratorDto>? Collaborators = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<int, PlaylistTrackContributorDto>? TrackContributors = null);

    /// <param name="CanExport">Whether the caller's playlists can be written into the library (the library owner's only).</param>
    public sealed record PlaylistsResponse(IReadOnlyList<PlaylistDto> Playlists, bool CanExport);

    public sealed record PlaylistSongsResult(int Added, int AlreadyPresent, PlaylistDto Playlist);

    public sealed record PlaylistRemoveSongsResult(int Removed, int Skipped, PlaylistDto Playlist);

    internal static async Task<IResult> ListPlaylists(
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ILibraryScopeResolver scopeResolver,
        IOwnerLookupService ownerLookup,
        CancellationToken ct,
        SnapshotCache? snapshots = null)
    {
        // Reading creates the playlist of a source that has none. When that failed, the next request has
        // to try again, and a write that failed does not move the snapshot.
        var complete = false;
        var listed = await SnapshotCache.ReadAsync(snapshots, db, currentUser.UserId, nameof(ListPlaylists), async () =>
        {
            var (playlists, sources) = await PlaylistProjection.LoadWithSourcePlaylistsAsync(db, currentUser.UserId, ct);
            var hasRelativeSmartRules = playlists.Any(p =>
                p.IsSmart
                && SmartPlaylistSerializer.TryDeserialize(p.SmartRulesJson) is { } parsed
                && SmartPlaylistSerializer.UsesRelativeTime(parsed));
            complete = !hasRelativeSmartRules && sources.Keys.All(id => playlists.Any(p => p.WishlistSourceId == id));
            var dtos = await PlaylistProjection.BuildAsync(db, scopeResolver, playlists, ct, sources);
            return dtos.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Id).ToList();
        }, ct, keep: () => complete);
        return Results.Ok(new PlaylistsResponse(
            listed,
            IsLibraryOwner(currentUser, ownerLookup)));
    }

    internal static async Task<IResult> GetPlaylist(
        int id,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        CancellationToken ct)
    {
        var playlist = await db.Playlists
            .AsNoTracking()
            .Include(p => p.Collaborators)
            .FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);
        if (!playlist.IsSmart)
        {
            playlist.Entries = await db.PlaylistEntries
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(e => e.PlaylistId == playlist.Id)
                .OrderBy(e => e.Position)
                .ThenBy(e => e.Id)
                .ToListAsync(ct);
        }
        return Results.Ok((await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0]);
    }

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private sealed record PlaylistExportSong(
        int Id,
        string? DestinationPath,
        string SourcePath,
        string FileName,
        string Extension,
        string? Title,
        string? Artist,
        string? Album,
        string? AlbumArtist,
        int? TrackNumber,
        int? Year,
        int? DurationSeconds,
        string? Isrc,
        bool IsSelf,
        bool ShowsHostDetails);

    internal static async Task<IResult> DownloadPlaylistZip(
        int id,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct,
        ZipDownloadConcurrencyGate? zipGate = null)
    {
        if (!options.Value.EnableDownloads)
            return DownloadFilename.DownloadsDisabled();

        var loaded = await LoadPlaylistForExportAsync(id, db, scopeResolver, ct);
        if (loaded is null)
            return NotFound(id);

        var (playlistName, songIds, songsById) = loaded.Value;
        return ZipArchiveStreamResult.ForSongs(
            DownloadFilename.ForPlaylistExport(playlistName, ".zip"),
            songIds.Where(songsById.ContainsKey).Select(id => songsById[id]).Select(s => new ZipSong(
                s.DestinationPath, s.SourcePath, s.FileName, s.Extension, s.Title, s.Artist ?? s.AlbumArtist, TrackNumber: null)),
            includeArtist: true, "playlist", options.Value, zipGate);
    }

    internal static async Task<IResult> ExportPlaylistFile(
        int id,
        string? format,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct)
    {
        if (!options.Value.EnableDownloads)
            return DownloadFilename.DownloadsDisabled();

        var normalizedFormat = string.IsNullOrWhiteSpace(format) ? "m3u8" : format.Trim().ToLowerInvariant();
        if (normalizedFormat is not ("m3u8" or "csv"))
            return Results.BadRequest(new { message = "Unsupported export format. Allowed values: m3u8, csv." });

        var loaded = await LoadPlaylistForExportAsync(id, db, scopeResolver, ct);
        if (loaded is null)
            return NotFound(id);

        var (playlistName, songIds, songsById) = loaded.Value;

        if (normalizedFormat == "m3u8")
        {
            var playlistsDir = PlaylistFolder.Resolve(options.Value);
            var m3uEntries = new List<M3uEntry>(songIds.Count);
            foreach (var songId in songIds)
            {
                if (!songsById.TryGetValue(songId, out var song))
                    continue;

                // Never expose server host paths for non-owner members or granted slices.
                string location;
                if (song.ShowsHostDetails
                    && song.IsSelf
                    && playlistsDir is not null
                    && !string.IsNullOrWhiteSpace(song.DestinationPath))
                {
                    location = M3uPlaylistWriter.BuildRelativePath(playlistsDir, song.DestinationPath);
                }
                else
                {
                    var ext = !string.IsNullOrWhiteSpace(song.Extension)
                        ? song.Extension
                        : Path.GetExtension(song.FileName);
                    location = DownloadFilename.ForSong(
                        song.TrackNumber,
                        song.Artist ?? song.AlbumArtist,
                        song.Title,
                        song.FileName,
                        ext);
                }

                m3uEntries.Add(new M3uEntry(
                    location,
                    song.Artist ?? song.AlbumArtist,
                    string.IsNullOrWhiteSpace(song.Title) ? Path.GetFileNameWithoutExtension(song.FileName) : song.Title,
                    song.DurationSeconds));
            }

            var content = M3uPlaylistWriter.BuildContentWithLocations(m3uEntries);
            var bytes = Utf8NoBom.GetBytes(content);
            var fileName = DownloadFilename.ForPlaylistExport(playlistName, ".m3u8");
            return Results.File(bytes, contentType: "audio/x-mpegurl; charset=utf-8", fileDownloadName: fileName);
        }

        var csvRows = new List<CsvPlaylistTrack>(songIds.Count);
        var pos = 0;
        foreach (var songId in songIds)
        {
            if (!songsById.TryGetValue(songId, out var song))
                continue;

            pos++;
            var ext = DownloadFilename.NormalizeExtension(
                !string.IsNullOrWhiteSpace(song.Extension) ? song.Extension : Path.GetExtension(song.FileName));
            var formatLabel = ext.Length > 1 ? ext[1..].ToUpperInvariant() : null;
            var title = string.IsNullOrWhiteSpace(song.Title)
                ? Path.GetFileNameWithoutExtension(song.FileName)
                : song.Title.Trim();
            var artist = (song.Artist ?? song.AlbumArtist ?? string.Empty).Trim();

            csvRows.Add(new CsvPlaylistTrack(
                Position: pos,
                Title: title,
                Artist: artist,
                Album: song.Album?.Trim(),
                AlbumArtist: song.AlbumArtist?.Trim(),
                TrackNumber: song.TrackNumber,
                Year: song.Year,
                DurationSeconds: song.DurationSeconds,
                Format: formatLabel,
                Isrc: song.Isrc?.Trim()));
        }

        var csvContent = PlaylistCsvWriter.BuildContent(csvRows);
        var csvBytes = Utf8NoBom.GetBytes(csvContent);
        var csvFileName = DownloadFilename.ForPlaylistExport(playlistName, ".csv");
        return Results.File(csvBytes, contentType: "text/csv; charset=utf-8", fileDownloadName: csvFileName);
    }

    private static async Task<(string Name, IReadOnlyList<int> SongIds, Dictionary<int, PlaylistExportSong> Songs)?> LoadPlaylistForExportAsync(
        int id,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        CancellationToken ct)
    {
        var playlist = await db.Playlists.AsNoTracking().Include(p => p.Entries).FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return null;

        var scope = await scopeResolver.ResolveAsync(db, ct);
        Dictionary<int, WishlistSource>? sources = null;
        var effectiveName = playlist.Name;
        if (playlist.WishlistSourceId is { } sourceId)
        {
            var source = await db.WishlistSources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sourceId, ct);
            if (source is not null)
            {
                sources = new Dictionary<int, WishlistSource> { [source.Id] = source };
                if (!string.IsNullOrWhiteSpace(source.Name))
                    effectiveName = source.Name;
            }
        }

        var resolved = await PlaylistProjection.ResolveAsync(db, scope, [playlist], ct, sources);
        var songIds = resolved[playlist.Id].SongIds;
        var targetIds = songIds.Distinct().ToList();
        var songsById = new Dictionary<int, PlaylistExportSong>(targetIds.Count);

        if (targetIds.Count > 0)
        {
            foreach (var slice in scope.Slices)
            {
                var remaining = targetIds.Where(songId => !songsById.ContainsKey(songId)).ToList();
                if (remaining.Count == 0)
                    break;

                var isSelf = slice.IsSelf;
                var showsHostDetails = slice.ShowsHostDetails;
                var sliceSongs = await scope.SongsFor(db, slice)
                    .AsNoTracking()
                    .Where(s => remaining.Contains(s.Id) && s.DeletedAtUtc == null)
                    .Select(s => new PlaylistExportSong(
                        s.Id,
                        s.DestinationPath,
                        s.SourcePath,
                        s.FileName,
                        s.Extension,
                        s.Title,
                        s.Artist,
                        s.Album,
                        s.AlbumArtist,
                        s.TrackNumber,
                        s.Year,
                        s.DurationSeconds,
                        s.Isrc,
                        isSelf,
                        showsHostDetails))
                    .ToListAsync(ct);

                foreach (var s in sliceSongs)
                    songsById.TryAdd(s.Id, s);
            }
        }

        return (effectiveName, songIds, songsById);
    }

    internal static async Task<IResult> CreatePlaylist(
        CreatePlaylistRequest body,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ILibraryScopeResolver scopeResolver,
        IOwnerLookupService ownerLookup,
        LibraryPlaylistExportQueue exportQueue,
        CancellationToken ct)
    {
        var name = NormalizeName(body.Name);
        if (name is null)
            return Results.BadRequest(new { message = "A playlist needs a name." });
        var requested = body.SongIds ?? [];
        if (requested.Length > MaxSongsPerRequest)
            return TooManySongs();

        var scope = await scopeResolver.ResolveAsync(db, ct);
        var playable = await PlaylistTracks.PlayableForCallerAsync(db, scope, requested, ct);

        var now = DateTime.UtcNow;
        var playlist = new Playlist
        {
            OwnerUserId = currentUser.UserId,
            Name = name,
            Description = NormalizeDescription(body.Description),
            ExportToLibrary = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };
        var addedBy = currentUser.UserId == Guid.Empty ? (Guid?)null : currentUser.UserId;
        var position = 0;
        foreach (var songId in requested.Where(playable.ContainsKey).Select(id => playable[id]).Distinct())
            playlist.Entries.Add(new PlaylistEntry { SongId = songId, Position = position++, AddedByUserId = addedBy, AddedAtUtc = now });

        db.Playlists.Add(playlist);
        await db.SaveChangesAsync(ct);
        if (IsLibraryOwner(currentUser, ownerLookup))
            exportQueue.Request();

        var dto = (await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0];
        return Results.Created($"/api/playlists/{playlist.Id}", dto);
    }

    internal static async Task<IResult> CreateSmartPlaylist(
        CreateSmartPlaylistRequest body,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ILibraryScopeResolver scopeResolver,
        IOwnerLookupService ownerLookup,
        LibraryPlaylistExportQueue exportQueue,
        CancellationToken ct)
    {
        var name = NormalizeName(body.Name);
        if (name is null)
            return Results.BadRequest(new { message = "A playlist needs a name." });

        var (validatedRules, ruleError) = SmartPlaylistValidator.Validate(body.Rules);
        if (ruleError is not null || validatedRules is null)
            return Results.BadRequest(new { message = ruleError ?? "Invalid smart playlist rules." });

        var export = false;
        if (body.ExportToLibrary == true)
        {
            if (!IsLibraryOwner(currentUser, ownerLookup))
                return Results.Json(
                    new { message = "Only the library owner's playlists are written into the library." },
                    statusCode: StatusCodes.Status403Forbidden);
            export = true;
        }

        var now = DateTime.UtcNow;
        var playlist = new Playlist
        {
            OwnerUserId = currentUser.UserId,
            Name = name,
            WishlistSourceId = null,
            SmartRulesJson = SmartPlaylistSerializer.Serialize(validatedRules),
            ExportToLibrary = export,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };

        db.Playlists.Add(playlist);
        await db.SaveChangesAsync(ct);
        if (export && IsLibraryOwner(currentUser, ownerLookup))
            exportQueue.Request();

        var dto = (await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0];
        return Results.Created($"/api/playlists/{playlist.Id}", dto);
    }

    internal static async Task<IResult> UpdateSmartPlaylistRules(
        int id,
        UpdateSmartPlaylistRulesRequest body,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ILibraryScopeResolver scopeResolver,
        IOwnerLookupService ownerLookup,
        LibraryPlaylistExportQueue exportQueue,
        CancellationToken ct)
    {
        var playlist = await db.Playlists.Include(p => p.Collaborators).FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);
        if (!IsPlaylistOwner(playlist, currentUser))
            return OwnerOnlyForbidden();
        if (!playlist.IsSmart)
            return Results.BadRequest(new { message = "Only smart playlists can have rules updated." });

        if (body.Name is not null)
        {
            var name = NormalizeName(body.Name);
            if (name is null)
                return Results.BadRequest(new { message = "A playlist needs a name." });
            playlist.Name = name;
        }

        var (validatedRules, ruleError) = SmartPlaylistValidator.Validate(body.Rules);
        if (ruleError is not null || validatedRules is null)
            return Results.BadRequest(new { message = ruleError ?? "Invalid smart playlist rules." });

        playlist.SmartRulesJson = SmartPlaylistSerializer.Serialize(validatedRules);
        playlist.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        if (playlist.ExportToLibrary && IsLibraryOwner(currentUser, ownerLookup))
            exportQueue.Request();

        var dto = (await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0];
        return Results.Ok(dto);
    }

    internal static async Task<IResult> PreviewSmartPlaylist(
        PreviewSmartPlaylistRequest body,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ILibraryScopeResolver scopeResolver,
        CancellationToken ct)
    {
        var (validatedRules, ruleError) = SmartPlaylistValidator.Validate(body.Rules);
        if (ruleError is not null || validatedRules is null)
            return Results.BadRequest(new { message = ruleError ?? "Invalid smart playlist rules." });

        var scope = await scopeResolver.ResolveAsync(db, ct);
        var candidates = await SmartPlaylistEvaluator.LoadCandidatesForScopeAsync(db, scope, currentUser.UserId, ct);
        var evaluated = SmartPlaylistEvaluator.Evaluate(candidates, validatedRules, DateTime.UtcNow, SmartPlaylistEvaluator.DefaultSampleLimit);

        var samples = evaluated.SampleTracks
            .Select(t => new SmartPlaylistPreviewTrackDto(
                t.Id,
                string.IsNullOrWhiteSpace(t.Title) ? "Untitled" : t.Title,
                string.IsNullOrWhiteSpace(t.Artist) ? "Unknown Artist" : t.Artist,
                t.Album,
                t.Genre,
                t.Year,
                t.DurationSeconds))
            .ToList();

        return Results.Ok(new SmartPlaylistPreviewResponse(evaluated.TotalMatchCount, samples));
    }

    internal const int MaxPreviewRows = 500;

    internal static async Task<IResult> PreviewImport(
        HttpRequest request,
        IM3uPlaylistParser parser,
        ListImporter importer,
        ICurrentUserAccessor currentUser,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct)
    {
        var (upload, problem) = await ReadImportUploadAsync(request, ct);
        if (upload is null)
            return problem!;

        using var turn = await importer.LockAsync(ct);
        var parsed = await ParseImportAsync(upload, parser, ct);
        if (parsed.List is not { } list)
            return Results.BadRequest(new { message = parsed.ErrorMessage });

        var plan = await importer.PlanAsync(list, excluded: null, ct);
        var matched = plan.Tracks.Where(t => t.Song is not null).ToList();
        var unmatched = plan.Tracks.Where(t => t.IsUnmatched).ToList();

        var canRequest = CanRequest(currentUser, options.Value);
        var wanted = canRequest ? plan.Tracks.Count(t => t.IsNew) : 0;
        var room = wanted > 0 ? (await importer.RequestRoomAsync(ct)).Remaining : 0;

        return Results.Ok(new PlaylistImportPreviewResponse(
            SuggestedName: list.IsOnePlaylist ? list.SuggestedName : null,
            FileName: upload.FileName,
            TotalEntries: list.Rows.Count + list.SkippedCount,
            DuplicateCount: plan.DuplicateCount,
            SkippedCount: list.SkippedCount,
            Playlists: plan.Playlists
                .Select(p => new PlaylistImportListDto(p.Name, p.Tracks.Count, p.Tracks.Count(t => t.Song is not null)))
                .ToList(),
            Matched: matched
                .Take(MaxPreviewRows)
                .Select(t => new PlaylistImportMatchedTrackDto(
                    t.Song!.Id, t.Song.Title, t.Song.Artist, t.Song.Album, t.Song.DurationSeconds, t.Song.MatchReason, t.Row.Index))
                .ToList(),
            MatchedCount: matched.Count,
            Unmatched: unmatched
                .Take(MaxPreviewRows)
                .Select(t => new PlaylistImportUnmatchedEntryDto(t.Row.Index, t.Row.DisplayText, t.Row.M3u?.RawLocation ?? ""))
                .ToList(),
            UnmatchedCount: unmatched.Count,
            CanRequest: canRequest,
            RequestCount: Math.Min(wanted, room),
            AlreadyRequestedCount: plan.Tracks.Count(t => t.IsAlreadyRequested),
            LeftOutCount: Math.Max(0, wanted - room)));
    }

    /// <summary>
    /// The import takes the file again rather than what the preview answered, so nothing the client
    /// worked out is trusted. Form fields: <c>file</c>, <c>name</c> (the one playlist's), <c>request</c>
    /// (<c>true</c> to ask for missing songs) and <c>excluded</c> (row numbers to leave out, comma separated).
    /// </summary>
    internal static async Task<IResult> ImportPlaylist(
        HttpRequest request,
        IM3uPlaylistParser parser,
        ListImporter importer,
        ICurrentUserAccessor currentUser,
        IOwnerLookupService ownerLookup,
        IOptions<MusicEnricherOptions> options,
        JobManager jobs,
        LibraryPlaylistExportQueue exportQueue,
        CancellationToken ct)
    {
        var (upload, problem) = await ReadImportUploadAsync(request, ct);
        if (upload is null)
            return problem!;

        var wantsSongs = string.Equals(upload.Form["request"], "true", StringComparison.OrdinalIgnoreCase);
        if (wantsSongs)
        {
            if (currentUser.User?.Can(Capability.DownloadMusic) != true)
                return Results.Json(
                    new { error = "capability_required", capability = nameof(Capability.DownloadMusic) },
                    statusCode: StatusCodes.Status403Forbidden);
            if (!MemberRequests.CanBeStored(options.Value.StorageMode, currentUser.UserId))
                return MemberRequests.StorageRefusal();
        }

        var excluded = new HashSet<int>();
        foreach (var part in upload.Form["excluded"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(part, out var index) && excluded.Count < ImportLists.MaxRows)
                excluded.Add(index);
        }

        ImportResult? result;
        using (await importer.LockAsync(ct))
        {
            var parsed = await ParseImportAsync(upload, parser, ct);
            if (parsed.List is not { } list)
                return Results.BadRequest(new { message = parsed.ErrorMessage });

            try
            {
                result = await importer.ImportAsync(list, excluded, upload.Form["name"], wantsSongs, ct);
            }
            catch (DbUpdateException)
            {
                return Results.Conflict(new { message = "Your library changed during the import. Import the file again." });
            }
        }

        if (result is null)
            return Results.BadRequest(new { message = "There is nothing to import: none of these songs are in your library." });

        if (result.Requested > 0)
            DownloadKick.For(jobs, currentUser.UserId, out _);
        if (result.PlaylistIds.Count > 0 && IsLibraryOwner(currentUser, ownerLookup))
            exportQueue.Request();

        return Results.Ok(new PlaylistImportResponse(
            result.PlaylistIds, result.CreatedPlaylists, result.InLibrary, result.Requested, result.AlreadyRequested, result.LeftOut));
    }

    private static bool CanRequest(ICurrentUserAccessor currentUser, MusicEnricherOptions options) =>
        currentUser.User?.Can(Capability.DownloadMusic) == true
        && MemberRequests.CanBeStored(options.StorageMode, currentUser.UserId);

    private sealed record ImportUpload(string FileName, IFormFile File, IFormCollection Form);

    private static async Task<(ImportUpload? Upload, IResult? Problem)> ReadImportUploadAsync(
        HttpRequest request, CancellationToken ct)
    {
        static (ImportUpload?, IResult?) Refuse(string message) => (null, Results.BadRequest(new { message }));

        if (!request.HasFormContentType)
            return Refuse("Upload the file as multipart form data.");

        // Room for the multipart boundaries and the form's other fields over the file cap, which is
        // enforced on the file itself below.
        const long maxBodyBytes = ImportLists.MaxFileSizeBytes + (256 * 1024);
        var bodySizeFeature = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySizeFeature is { IsReadOnly: false })
            bodySizeFeature.MaxRequestBodySize = maxBodyBytes;
        request.HttpContext.Features.Set<IFormFeature>(new FormFeature(request, new FormOptions
        {
            MultipartBodyLengthLimit = maxBodyBytes,
            ValueLengthLimit = 128 * 1024,
            ValueCountLimit = 8,
        }));

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
        {
            return Refuse("The file is too large (maximum 12 MB) or the upload is malformed.");
        }

        var file = form.Files.GetFile("file") ?? (form.Files.Count > 0 ? form.Files[0] : null);
        if (file is null)
            return Refuse("Choose a file to upload.");

        // Only ever shown and read for its extension, never used as a path.
        var fileName = Path.GetFileName(file.FileName ?? string.Empty);
        if (!ImportLists.IsSupportedExtension(fileName))
            return Refuse(ImportLists.UnsupportedExtension);
        if (file.Length == 0)
            return Refuse("The file is empty.");
        if (file.Length > ImportLists.MaxFileSizeBytes)
            return Refuse("The file is too large (maximum 12 MB).");

        return (new ImportUpload(fileName, file, form), null);
    }

    private static async Task<ImportListOutcome> ParseImportAsync(
        ImportUpload upload, IM3uPlaylistParser parser, CancellationToken ct)
    {
        await using var stream = upload.File.OpenReadStream();
        return await ImportLists.ParseAsync(upload.FileName, stream, parser, ct);
    }

    internal static async Task<IResult> UpdatePlaylist(
        int id,
        UpdatePlaylistRequest body,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ILibraryScopeResolver scopeResolver,
        IOwnerLookupService ownerLookup,
        ILibraryPlaylistExporter exporter,
        LibraryPlaylistExportQueue exportQueue,
        CancellationToken ct)
    {
        var playlist = await db.Playlists
            .Include(p => p.Entries)
            .Include(p => p.Collaborators)
            .FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);
        if (!IsPlaylistOwner(playlist, currentUser))
            return OwnerOnlyForbidden();

        if (body.Name is not null || body.Description is not null)
        {
            var source = await ImportedSourceAsync(db, playlist, ct);
            if (body.Name is not null)
            {
                if (playlist.WishlistSourceId is not null && source is null)
                    return Results.BadRequest(new { message = "A synced playlist keeps the name of the playlist it follows." });
                var name = NormalizeName(body.Name);
                if (name is null)
                    return Results.BadRequest(new { message = "A playlist needs a name." });
                playlist.Name = name;
                source?.Name = name;
            }

            if (body.Description is not null)
            {
                if (playlist.WishlistSourceId is not null && source is null)
                    return Results.BadRequest(new { message = "A synced playlist cannot have a custom description." });
                playlist.Description = NormalizeDescription(body.Description);
            }
        }

        string? fileToRemove = null;
        if (body.ExportToLibrary is { } export)
        {
            if (!IsLibraryOwner(currentUser, ownerLookup))
                return Results.Json(
                    new { message = "Only the library owner's playlists are written into the library." },
                    statusCode: StatusCodes.Status403Forbidden);
            playlist.ExportToLibrary = export;
            if (!export)
            {
                fileToRemove = playlist.ExportFilePath;
                playlist.ExportFilePath = null;
                playlist.ExportedAtUtc = null;
            }
        }

        playlist.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await exporter.RemoveFileAsync(fileToRemove, ct);
        if (IsLibraryOwner(currentUser, ownerLookup))
            exportQueue.Request();

        return Results.Ok((await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0]);
    }

    internal static async Task<IResult> DeletePlaylist(
        int id,
        MusicHoarderDbContext db,
        ILibraryPlaylistExporter exporter,
        IPlaylistCoverStore coverStore,
        CancellationToken ct,
        ICurrentUserAccessor? currentUser = null)
    {
        var playlist = await db.Playlists.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);
        if (currentUser is not null && !IsPlaylistOwner(playlist, currentUser))
            return OwnerOnlyForbidden();
        var source = await ImportedSourceAsync(db, playlist, ct);
        if (playlist.WishlistSourceId is not null && source is null)
            return Results.BadRequest(new
            {
                message = "A synced playlist goes when its source does: remove the source under Wishlist.",
            });

        var file = playlist.ExportFilePath;
        var coverPath = playlist.CoverImagePath;
        db.Playlists.Remove(playlist);
        // An imported list exists only as this playlist. What it asked for stays on the wishlist.
        if (source is not null)
            db.WishlistSources.Remove(source);
        await db.SaveChangesAsync(ct);
        await exporter.RemoveFileAsync(file, ct);
        await coverStore.DeleteAsync(coverPath, ct);
        return Results.Ok(new { message = "Playlist deleted." });
    }

    internal static async Task<IResult> GetPlaylistCover(
        int id,
        HttpContext httpContext,
        MusicHoarderDbContext db,
        IPlaylistCoverStore coverStore,
        CancellationToken ct)
    {
        var playlist = await db.Playlists.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null || string.IsNullOrWhiteSpace(playlist.CoverImagePath) || !coverStore.Exists(playlist.CoverImagePath))
            return Results.NotFound(new { message = $"Cover for playlist {id} not found." });

        httpContext.Response.Headers.CacheControl = httpContext.Request.Query.ContainsKey("v")
            ? "private, max-age=31536000, immutable"
            : "private, no-cache";
        return Results.File(playlist.CoverImagePath, playlist.CoverContentType ?? "image/jpeg");
    }

    internal static async Task<IResult> UploadPlaylistCover(
        int id,
        HttpRequest httpRequest,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        IPlaylistCoverStore coverStore,
        CancellationToken ct,
        ICurrentUserAccessor? currentUser = null)
    {
        if (httpRequest.ContentLength is > MaxCoverUploadBytes + 1024 * 64)
            return Results.Json(
                new { message = "Cover image must be 10 MB or smaller." },
                statusCode: StatusCodes.Status413PayloadTooLarge);

        var bodySizeFeature = httpRequest.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySizeFeature is { IsReadOnly: false })
            bodySizeFeature.MaxRequestBodySize = MaxCoverUploadBytes + 1024 * 64;
        if (!httpRequest.HasFormContentType)
            return Results.BadRequest(new { message = "Expected multipart/form-data upload." });

        IFormCollection form;
        try
        {
            if (httpRequest.HttpContext.Features.Get<IFormFeature>()?.Form is null)
            {
                httpRequest.HttpContext.Features.Set<IFormFeature>(new FormFeature(httpRequest, new FormOptions
                {
                    MultipartBodyLengthLimit = MaxCoverUploadBytes + 1024 * 64,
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

        var playlist = await db.Playlists
            .Include(p => p.Entries)
            .Include(p => p.Collaborators)
            .FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);
        if (currentUser is not null && !IsPlaylistOwner(playlist, currentUser))
            return OwnerOnlyForbidden();

        var source = await ImportedSourceAsync(db, playlist, ct);
        if (playlist.WishlistSourceId is not null && source is null)
            return Results.BadRequest(new { message = "A synced playlist keeps the cover of the playlist it follows." });

        var file = form.Files.GetFile("file") ?? (form.Files.Count > 0 ? form.Files[0] : null);
        if (file is null || file.Length == 0)
            return Results.BadRequest(new { message = "Cover image file is required." });

        if (file.Length > MaxCoverUploadBytes)
            return Results.Json(
                new { message = "Cover image must be 10 MB or smaller." },
                statusCode: StatusCodes.Status413PayloadTooLarge);

        byte[] bytes;
        await using (var stream = file.OpenReadStream())
        using (var ms = new MemoryStream((int)Math.Min(file.Length, MaxCoverUploadBytes)))
        {
            var buffer = new byte[81920];
            int totalRead = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                totalRead += read;
                if (totalRead > MaxCoverUploadBytes)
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

        var previousPath = playlist.CoverImagePath;
        var savedPath = await coverStore.SaveAsync(playlist.Id, bytes, contentType, ct);

        var now = DateTime.UtcNow;
        playlist.CoverImagePath = savedPath;
        playlist.CoverContentType = contentType;
        playlist.CoverUpdatedAtUtc = now;
        playlist.UpdatedAtUtc = now;
        await db.SaveChangesAsync(ct);

        if (!string.IsNullOrWhiteSpace(previousPath)
            && !string.Equals(previousPath, savedPath, StringComparison.Ordinal))
        {
            await coverStore.DeleteAsync(previousPath, ct);
        }

        return Results.Ok((await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0]);
    }

    internal static async Task<IResult> DeletePlaylistCover(
        int id,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        IPlaylistCoverStore coverStore,
        CancellationToken ct,
        ICurrentUserAccessor? currentUser = null)
    {
        var playlist = await db.Playlists
            .Include(p => p.Entries)
            .Include(p => p.Collaborators)
            .FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);
        if (currentUser is not null && !IsPlaylistOwner(playlist, currentUser))
            return OwnerOnlyForbidden();

        var source = await ImportedSourceAsync(db, playlist, ct);
        if (playlist.WishlistSourceId is not null && source is null)
            return Results.BadRequest(new { message = "A synced playlist keeps the cover of the playlist it follows." });

        var previousPath = playlist.CoverImagePath;
        playlist.CoverImagePath = null;
        playlist.CoverContentType = null;
        playlist.CoverUpdatedAtUtc = null;
        playlist.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await coverStore.DeleteAsync(previousPath, ct);

        return Results.Ok((await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0]);
    }

    internal static async Task<IResult> AddSongs(
        int id,
        PlaylistSongsRequest body,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ILibraryScopeResolver scopeResolver,
        IOwnerLookupService ownerLookup,
        LibraryPlaylistExportQueue exportQueue,
        CancellationToken ct)
    {
        var requested = body.SongIds ?? [];
        if (requested.Length == 0)
            return Results.BadRequest(new { message = "No songs to add." });
        if (requested.Length > MaxSongsPerRequest)
            return TooManySongs();

        var playlist = await db.Playlists
            .Include(p => p.Entries)
            .Include(p => p.Collaborators)
            .FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);
        if (!CanEditTracks(playlist, currentUser))
            return EditorOnlyForbidden();
        if (playlist.IsSmart)
            return SmartPlaylistManualEditRejected();

        var scope = await scopeResolver.ResolveAsync(db, ct);
        var playable = await PlaylistTracks.PlayableForCallerAsync(db, scope, requested, ct);
        if (playable.Count == 0)
            return Results.NotFound(new { message = "Those songs are not in your library." });

        // What already plays, synced tracks included, so a song is never on a playlist twice.
        var current = (await PlaylistProjection.ResolveAsync(db, scope, [playlist], ct))[playlist.Id];
        var present = current.SongIds.ToHashSet();
        present.UnionWith(playlist.Entries.Select(e => e.SongId));

        var now = DateTime.UtcNow;
        var addedBy = currentUser.UserId == Guid.Empty ? (Guid?)null : currentUser.UserId;
        var position = playlist.Entries.Count == 0 ? 0 : playlist.Entries.Max(e => e.Position) + 1;
        int added = 0, alreadyPresent = 0;
        foreach (var requestedId in requested)
        {
            if (!playable.TryGetValue(requestedId, out var songId))
                continue;
            if (!present.Add(songId))
            {
                alreadyPresent++;
                continue;
            }
            playlist.Entries.Add(new PlaylistEntry { SongId = songId, Position = position++, AddedByUserId = addedBy, AddedAtUtc = now });
            added++;
        }

        if (added > 0)
        {
            playlist.UpdatedAtUtc = now;
            await db.SaveChangesAsync(ct);
            if (ShouldRequestLibraryExport(playlist, currentUser, ownerLookup))
                exportQueue.Request();
        }

        var dto = (await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0];
        return Results.Ok(new PlaylistSongsResult(added, alreadyPresent, dto));
    }

    internal static async Task<IResult> RemoveSong(
        int id,
        int songId,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ILibraryScopeResolver scopeResolver,
        IOwnerLookupService ownerLookup,
        LibraryPlaylistExportQueue exportQueue,
        CancellationToken ct)
    {
        var playlist = await db.Playlists
            .Include(p => p.Entries)
            .Include(p => p.Collaborators)
            .FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);
        if (!CanEditTracks(playlist, currentUser))
            return EditorOnlyForbidden();
        if (playlist.IsSmart)
            return SmartPlaylistManualEditRejected();

        // An import rewrites the same rows by position, so one read here could be another song's by now.
        using var turn = await ListImporter.LockAsync(playlist.OwnerUserId, ct);

        // An imported list follows nothing, so its own tracks can go too. What they asked for stays on the
        // wishlist.
        var source = await ImportedSourceAsync(db, playlist, ct);
        var sources = source is null ? [] : new Dictionary<int, WishlistSource> { [source.Id] = source };
        var refs = (await PlaylistTracks.LoadRefsAsync(db, [playlist], sources, ct))[playlist.Id];

        // The client names the song it plays, which for a track pointing at a since-merged duplicate
        // is the keeper — so match on both.
        var scope = await scopeResolver.ResolveAsync(db, ct);
        var playable = await PlaylistTracks.PlayableForCallerAsync(db, scope, refs.Select(r => r.SongId).OfType<int>().ToList(), ct);
        bool Plays(int? id) => id is { } raw && (raw == songId || (playable.TryGetValue(raw, out var target) && target == songId));
        var entries = playlist.Entries.Where(e => Plays(e.SongId)).ToList();
        var itemIds = refs.Where(r => r.FromSource && Plays(r.SongId)).Select(r => r.WishlistItemId).OfType<int>().ToList();

        if (entries.Count == 0 && itemIds.Count == 0)
        {
            var current = (await PlaylistProjection.ResolveAsync(db, scope, [playlist], ct))[playlist.Id];
            return current.SongIds.Contains(songId)
                ? Results.BadRequest(new { message = "This song comes from the playlist this one follows; remove it there." })
                : Results.NotFound(new { message = "That song is not on this playlist." });
        }

        await RemoveTracksAsync(db, playlist, entries, source, itemIds, currentUser, ownerLookup, exportQueue, ct);

        return Results.Ok((await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0]);
    }

    internal static async Task<IResult> RemoveSongs(
        int id,
        PlaylistSongsRequest body,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ILibraryScopeResolver scopeResolver,
        IOwnerLookupService ownerLookup,
        LibraryPlaylistExportQueue exportQueue,
        CancellationToken ct)
    {
        var requested = body.SongIds ?? [];
        if (requested.Length == 0)
            return Results.BadRequest(new { message = "No songs to remove." });
        if (requested.Length > MaxSongsPerRequest)
            return TooManySongs();

        var playlist = await db.Playlists
            .Include(p => p.Entries)
            .Include(p => p.Collaborators)
            .FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);
        if (!CanEditTracks(playlist, currentUser))
            return EditorOnlyForbidden();
        if (playlist.IsSmart)
            return SmartPlaylistManualEditRejected();

        // An import rewrites the same rows by position, so one read here could be another song's by now.
        using var turn = await ListImporter.LockAsync(playlist.OwnerUserId, ct);

        // An imported list follows nothing, so its own tracks can go too. Synced remote tracks are skipped.
        var source = await ImportedSourceAsync(db, playlist, ct);
        var sources = source is null ? [] : new Dictionary<int, WishlistSource> { [source.Id] = source };
        var refs = (await PlaylistTracks.LoadRefsAsync(db, [playlist], sources, ct))[playlist.Id];

        // The client names the songs it plays, which for tracks pointing at since-merged duplicates
        // are the keepers — so match on both.
        var scope = await scopeResolver.ResolveAsync(db, ct);
        var playable = await PlaylistTracks.PlayableForCallerAsync(
            db, scope, refs.Select(r => r.SongId).OfType<int>().ToList(), ct);

        int ResolvedId(int raw) => playable.TryGetValue(raw, out var target) ? target : raw;

        var requestedSet = requested.ToHashSet();
        var matchedRequested = new HashSet<int>();

        var entriesToRemove = new List<PlaylistEntry>();
        foreach (var entry in playlist.Entries)
        {
            var resolved = ResolvedId(entry.SongId);
            if (requestedSet.Contains(entry.SongId))
            {
                entriesToRemove.Add(entry);
                matchedRequested.Add(entry.SongId);
            }
            else if (requestedSet.Contains(resolved))
            {
                entriesToRemove.Add(entry);
                matchedRequested.Add(resolved);
            }
        }

        var itemIdsToRemove = new HashSet<int>();
        if (source is not null)
        {
            foreach (var r in refs)
            {
                if (!r.FromSource || r.SongId is not { } raw || r.WishlistItemId is not { } wishlistItemId)
                    continue;
                var resolved = ResolvedId(raw);
                if (requestedSet.Contains(raw))
                {
                    itemIdsToRemove.Add(wishlistItemId);
                    matchedRequested.Add(raw);
                }
                else if (requestedSet.Contains(resolved))
                {
                    itemIdsToRemove.Add(wishlistItemId);
                    matchedRequested.Add(resolved);
                }
            }
        }

        var removed = matchedRequested.Count;
        var skipped = requestedSet.Count - removed;

        if (entriesToRemove.Count > 0 || itemIdsToRemove.Count > 0)
            await RemoveTracksAsync(
                db, playlist, entriesToRemove, source, itemIdsToRemove, currentUser, ownerLookup, exportQueue, ct);

        var dto = (await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0];
        return Results.Ok(new PlaylistRemoveSongsResult(removed, skipped, dto));
    }

    /// <summary>Drops the playlist's own entries and the imported source's tracks, then saves.</summary>
    private static async Task RemoveTracksAsync(
        MusicHoarderDbContext db,
        Playlist playlist,
        IReadOnlyList<PlaylistEntry> entries,
        WishlistSource? source,
        IReadOnlyCollection<int> wishlistItemIds,
        ICurrentUserAccessor currentUser,
        IOwnerLookupService ownerLookup,
        LibraryPlaylistExportQueue exportQueue,
        CancellationToken ct)
    {
        foreach (var entry in entries)
            playlist.Entries.Remove(entry);
        if (wishlistItemIds.Count > 0)
            db.WishlistSourceTracks.RemoveRange(await db.WishlistSourceTracks
                .IgnoreQueryFilters()
                .Where(t => t.WishlistSourceId == source!.Id && wishlistItemIds.Contains(t.WishlistItemId))
                .ToListAsync(ct));
        playlist.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        if (ShouldRequestLibraryExport(playlist, currentUser, ownerLookup))
            exportQueue.Request();
    }

    internal static async Task<IResult> ReorderSongs(
        int id,
        PlaylistSongsRequest body,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ILibraryScopeResolver scopeResolver,
        IOwnerLookupService ownerLookup,
        LibraryPlaylistExportQueue exportQueue,
        CancellationToken ct)
    {
        var order = body.SongIds ?? [];
        var playlist = await db.Playlists
            .Include(p => p.Entries)
            .Include(p => p.Collaborators)
            .FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);
        if (!CanEditTracks(playlist, currentUser))
            return EditorOnlyForbidden();
        if (playlist.IsSmart)
            return SmartPlaylistManualEditRejected();

        var scope = await scopeResolver.ResolveAsync(db, ct);
        var playable = await PlaylistTracks.PlayableForCallerAsync(db, scope, playlist.Entries.Select(e => e.SongId).ToList(), ct);
        var rank = new Dictionary<int, int>();
        for (var i = 0; i < order.Length; i++)
            rank.TryAdd(order[i], i);

        // Songs named in the body take its order; anything it left out (a song no longer visible,
        // or one added meanwhile on another device) keeps its relative place after them.
        var reordered = playlist.Entries
            .OrderBy(e => rank.TryGetValue(playable.GetValueOrDefault(e.SongId, e.SongId), out var r) ? r : int.MaxValue)
            .ThenBy(e => e.Position)
            .ThenBy(e => e.Id)
            .ToList();
        for (var i = 0; i < reordered.Count; i++)
            reordered[i].Position = i;

        playlist.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        if (ShouldRequestLibraryExport(playlist, currentUser, ownerLookup))
            exportQueue.Request();

        return Results.Ok((await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0]);
    }

    // ── Collaborators ───────────────────────────────────────────────────────────────────────

    internal static async Task<IResult> ListCollaborators(
        int id,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        CancellationToken ct)
    {
        var playlist = await db.Playlists
            .AsNoTracking()
            .Include(p => p.Collaborators)
            .FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);

        var knownIds = playlist.Collaborators.Select(c => c.UserId).Append(playlist.OwnerUserId).Distinct().ToList();
        var knownUsers = await db.Users
            .AsNoTracking()
            .Where(u => knownIds.Contains(u.Id))
            .Select(u => new { u.Id, u.DisplayName, u.Email })
            .ToDictionaryAsync(u => u.Id, u => PlaylistProjection.FormatDisplayName(u.DisplayName, u.Email), ct);

        var owner = new PlaylistCollaboratorAccountDto(
            playlist.OwnerUserId,
            knownUsers.GetValueOrDefault(playlist.OwnerUserId, "Owner"));

        var collaborators = playlist.Collaborators
            .OrderBy(c => c.AddedAtUtc)
            .ThenBy(c => c.Id)
            .Select(c => new PlaylistCollaboratorDto(
                c.UserId,
                knownUsers.GetValueOrDefault(c.UserId, "Unknown"),
                PlaylistProjection.RoleToString(c.Role),
                c.AddedAtUtc))
            .ToList();

        List<PlaylistCollaboratorAccountDto> eligibleUsers = [];
        if (IsPlaylistOwner(playlist, currentUser))
        {
            var excludeIds = knownIds.ToHashSet();
            var candidates = await db.Users
                .AsNoTracking()
                .Where(u => !u.IsDisabled && u.DeletedAtUtc == null && u.Role != UserRole.Demo && !excludeIds.Contains(u.Id))
                .Select(u => new { u.Id, u.DisplayName, u.Email })
                .ToListAsync(ct);

            eligibleUsers = candidates
                .Select(u => new PlaylistCollaboratorAccountDto(u.Id, PlaylistProjection.FormatDisplayName(u.DisplayName, u.Email)))
                .OrderBy(u => u.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        return Results.Ok(new PlaylistCollaboratorsResponse(owner, collaborators, eligibleUsers));
    }

    internal static async Task<IResult> AddCollaborator(
        int id,
        AddPlaylistCollaboratorRequest body,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ILibraryScopeResolver scopeResolver,
        CancellationToken ct)
    {
        var playlist = await db.Playlists
            .Include(p => p.Entries)
            .Include(p => p.Collaborators)
            .FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);
        if (!IsPlaylistOwner(playlist, currentUser))
            return OwnerOnlyForbidden();
        if (playlist.IsSmart || (playlist.WishlistSourceId is not null && await ImportedSourceAsync(db, playlist, ct) is null))
            return Results.BadRequest(new { message = "Only native and imported playlists can have collaborators." });

        if (!TryParseCollaboratorRole(body.Role ?? "editor", out var role))
            return Results.BadRequest(new { message = "Invalid role. Allowed values: viewer, editor." });

        User? target = null;
        if (body.UserId is { } targetUserId && targetUserId != Guid.Empty)
        {
            target = await db.Users.AsNoTracking().FirstOrDefaultAsync(
                u => u.Id == targetUserId && !u.IsDisabled && u.DeletedAtUtc == null && u.Role != UserRole.Demo, ct);
        }
        else if (!string.IsNullOrWhiteSpace(body.Identifier))
        {
            var raw = body.Identifier.Trim();
            var normalized = User.Normalize(raw);
            var activeUsers = await db.Users.AsNoTracking()
                .Where(u => !u.IsDisabled && u.DeletedAtUtc == null && u.Role != UserRole.Demo)
                .ToListAsync(ct);
            target = activeUsers.FirstOrDefault(u =>
                u.EmailNormalized == normalized
                || string.Equals(u.DisplayName?.Trim(), raw, StringComparison.OrdinalIgnoreCase));
        }

        if (target is null)
            return Results.NotFound(new { message = "Account not found." });
        if (target.Id == playlist.OwnerUserId)
            return Results.BadRequest(new { message = "The playlist owner already has full access." });

        if (playlist.Collaborators.Any(c => c.UserId == target.Id))
            return Results.Conflict(new { message = "That account is already a collaborator on this playlist." });

        var now = DateTime.UtcNow;
        playlist.Collaborators.Add(new PlaylistCollaborator
        {
            PlaylistId = playlist.Id,
            UserId = target.Id,
            Role = role,
            InvitedByUserId = currentUser.UserId,
            AddedAtUtc = now,
        });
        playlist.UpdatedAtUtc = now;
        await db.SaveChangesAsync(ct);

        var dto = (await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0];
        return Results.Ok(dto);
    }

    internal static async Task<IResult> UpdateCollaboratorRole(
        int id,
        Guid userId,
        UpdatePlaylistCollaboratorRoleRequest body,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ILibraryScopeResolver scopeResolver,
        CancellationToken ct)
    {
        var playlist = await db.Playlists
            .Include(p => p.Entries)
            .Include(p => p.Collaborators)
            .FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);
        if (!IsPlaylistOwner(playlist, currentUser))
            return OwnerOnlyForbidden();

        if (!TryParseCollaboratorRole(body.Role, out var role))
            return Results.BadRequest(new { message = "Invalid role. Allowed values: viewer, editor." });

        var collaborator = playlist.Collaborators.FirstOrDefault(c => c.UserId == userId);
        if (collaborator is null)
            return Results.NotFound(new { message = "Collaborator not found." });

        collaborator.Role = role;
        playlist.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        var dto = (await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0];
        return Results.Ok(dto);
    }

    internal static async Task<IResult> RemoveCollaborator(
        int id,
        Guid userId,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        ILibraryScopeResolver scopeResolver,
        CancellationToken ct)
    {
        var playlist = await db.Playlists
            .Include(p => p.Entries)
            .Include(p => p.Collaborators)
            .FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);
        if (!IsPlaylistOwner(playlist, currentUser))
            return OwnerOnlyForbidden();

        var collaborator = playlist.Collaborators.FirstOrDefault(c => c.UserId == userId);
        if (collaborator is null)
            return Results.NotFound(new { message = "Collaborator not found." });

        playlist.Collaborators.Remove(collaborator);
        db.PlaylistCollaborators.Remove(collaborator);
        playlist.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        var dto = (await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0];
        return Results.Ok(dto);
    }

    internal static async Task<IResult> LeavePlaylist(
        int id,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        CancellationToken ct)
    {
        var playlist = await db.Playlists
            .Include(p => p.Collaborators)
            .FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);
        if (playlist.OwnerUserId == currentUser.UserId)
            return Results.BadRequest(new { message = "The playlist owner cannot leave their own playlist." });

        var collaborator = playlist.Collaborators.FirstOrDefault(c => c.UserId == currentUser.UserId);
        if (collaborator is null)
            return NotFound(id);

        playlist.Collaborators.Remove(collaborator);
        db.PlaylistCollaborators.Remove(collaborator);
        playlist.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return Results.Ok(new { message = "Left playlist." });
    }

    private static bool TryParseCollaboratorRole(string? raw, out PlaylistCollaboratorRole role)
    {
        if (string.Equals(raw?.Trim(), "viewer", StringComparison.OrdinalIgnoreCase))
        {
            role = PlaylistCollaboratorRole.Viewer;
            return true;
        }
        if (string.Equals(raw?.Trim(), "editor", StringComparison.OrdinalIgnoreCase))
        {
            role = PlaylistCollaboratorRole.Editor;
            return true;
        }
        role = default;
        return false;
    }

    private static bool IsPlaylistOwner(Playlist playlist, ICurrentUserAccessor currentUser) =>
        currentUser.UserId == Guid.Empty || playlist.OwnerUserId == currentUser.UserId;

    private static bool CanEditTracks(Playlist playlist, ICurrentUserAccessor currentUser) =>
        IsPlaylistOwner(playlist, currentUser)
        || playlist.Collaborators.Any(c => c.UserId == currentUser.UserId && c.Role == PlaylistCollaboratorRole.Editor);

    private static bool ShouldRequestLibraryExport(
        Playlist playlist, ICurrentUserAccessor currentUser, IOwnerLookupService ownerLookup) =>
        IsLibraryOwner(currentUser, ownerLookup)
        || (playlist.ExportToLibrary && playlist.OwnerUserId == ownerLookup.OwnerUserId);

    private static IResult OwnerOnlyForbidden() =>
        Results.Json(
            new { message = "Only the playlist owner can perform this action." },
            statusCode: StatusCodes.Status403Forbidden);

    private static IResult EditorOnlyForbidden() =>
        Results.Json(
            new { message = "You need editor access to modify tracks on this playlist." },
            statusCode: StatusCodes.Status403Forbidden);

    private static async Task<WishlistSource?> ImportedSourceAsync(
        MusicHoarderDbContext db, Playlist playlist, CancellationToken ct) =>
        playlist.WishlistSourceId is { } id
            ? await db.WishlistSources
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(
                    s => s.Id == id && s.OwnerUserId == playlist.OwnerUserId && s.SourceType == WishlistSourceType.ImportedList, ct)
            : null;

    private static string? NormalizeName(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;
        return trimmed.Length > MaxNameLength ? trimmed[..MaxNameLength].Trim() : trimmed;
    }

    private static string? NormalizeDescription(string? description)
    {
        var trimmed = description?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;
        return trimmed.Length > MaxDescriptionLength ? trimmed[..MaxDescriptionLength].Trim() : trimmed;
    }

    /// <summary>
    /// Whether the caller's playlists go into the destination library: only the library owner's, whose
    /// library it is (<see cref="LibraryPlaylistExporter"/> exports nobody else's).
    /// </summary>
    private static bool IsLibraryOwner(ICurrentUserAccessor currentUser, IOwnerLookupService ownerLookup) =>
        currentUser.User is { IsAdmin: true } && currentUser.UserId == ownerLookup.OwnerUserId;

    private static IResult NotFound(int id) =>
        Results.NotFound(new { message = $"Playlist {id} not found." });

    private static IResult TooManySongs() =>
        Results.BadRequest(new { message = $"At most {MaxSongsPerRequest} songs at a time." });

    private static IResult SmartPlaylistManualEditRejected() =>
        Results.BadRequest(new { message = "Smart playlists update automatically from their rules and cannot be edited manually." });
}
