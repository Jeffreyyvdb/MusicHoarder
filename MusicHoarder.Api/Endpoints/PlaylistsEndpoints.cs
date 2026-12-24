using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Sharing;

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

    public static IEndpointRouteBuilder MapPlaylistsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/playlists").WithTags("Playlists");

        group.MapGet("", ListPlaylists)
            .WithName("ListPlaylists")
            .WithSummary("The caller's playlists — made here, and one per collected Spotify/Deezer/YouTube playlist — each with its playable song ids in order.");
        group.MapPost("", CreatePlaylist)
            .WithName("CreatePlaylist")
            .WithSummary("Make a playlist, optionally with its first songs.");
        group.MapPost("/import/preview", PreviewImport)
            .DisableAntiforgery()
            .WithName("PreviewPlaylistImport")
            .WithSummary("Parse an uploaded .m3u or .m3u8 file and preview which tracks match the caller's library.");
        group.MapPost("/import", ImportPlaylist)
            .WithName("ImportPlaylist")
            .WithSummary("Create a native playlist from confirmed matched song ids.");
        group.MapGet("/{id:int}", GetPlaylist)
            .WithName("GetPlaylist")
            .WithSummary("One playlist with its playable song ids in order.");
        group.MapPatch("/{id:int}", UpdatePlaylist)
            .WithName("UpdatePlaylist")
            .WithSummary("Rename a playlist, or switch its export to the library's playlists folder.");
        group.MapDelete("/{id:int}", DeletePlaylist)
            .WithName("DeletePlaylist")
            .WithSummary("Delete a playlist made here (and its exported file).");
        group.MapPost("/{id:int}/songs", AddSongs)
            .WithName("AddPlaylistSongs")
            .WithSummary("Add songs to the end of a playlist; songs already on it are skipped.");
        group.MapPut("/{id:int}/songs", ReorderSongs)
            .WithName("ReorderPlaylistSongs")
            .WithSummary("Reorder the songs added in MusicHoarder (a synced playlist's own tracks keep the remote order).");
        group.MapDelete("/{id:int}/songs/{songId:int}", RemoveSong)
            .WithName("RemovePlaylistSong")
            .WithSummary("Remove a song added in MusicHoarder from a playlist.");

        return app;
    }

    public sealed record CreatePlaylistRequest(string? Name, int[]? SongIds);

    public sealed record ImportPlaylistRequest(string? Name, int[]? SongIds);

    public sealed record UpdatePlaylistRequest(string? Name, bool? ExportToLibrary);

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

    public sealed record PlaylistImportPreviewResponse(
        string SuggestedName,
        string FileName,
        int TotalEntries,
        int DuplicateCount,
        IReadOnlyList<PlaylistImportMatchedTrackDto> Matched,
        IReadOnlyList<PlaylistImportUnmatchedEntryDto> Unmatched);

    /// <param name="Type"><c>spotifyLiked</c>, <c>spotifyPlaylist</c>, <c>deezer</c> or <c>youtube</c>.</param>
    public sealed record PlaylistSourceDto(
        int Id, string Type, string Name, string? ImageUrl, string? Url, bool AutoSync, DateTime? LastSyncedAtUtc);

    /// <param name="SongIds">What plays, in order: a synced playlist's tracks, then the ones added here.</param>
    /// <param name="AddedSongIds">The songs added in MusicHoarder — the ones that can be removed or reordered here.</param>
    /// <param name="MissingCount">A synced playlist's tracks that are not in the library yet.</param>
    public sealed record PlaylistDto(
        int Id,
        string Name,
        PlaylistSourceDto? Source,
        IReadOnlyList<int> SongIds,
        IReadOnlyList<int> AddedSongIds,
        int MissingCount,
        bool ExportToLibrary,
        DateTime? ExportedAtUtc,
        DateTime CreatedAtUtc,
        DateTime UpdatedAtUtc);

    /// <param name="CanExport">Whether the caller's playlists can be written into the library (the library owner's only).</param>
    public sealed record PlaylistsResponse(IReadOnlyList<PlaylistDto> Playlists, bool CanExport);

    public sealed record PlaylistSongsResult(int Added, int AlreadyPresent, PlaylistDto Playlist);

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
            complete = sources.Keys.All(id => playlists.Any(p => p.WishlistSourceId == id));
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
        var playlist = await db.Playlists.AsNoTracking().Include(p => p.Entries).FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);
        return Results.Ok((await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0]);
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
            ExportToLibrary = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };
        var position = 0;
        foreach (var songId in requested.Where(playable.ContainsKey).Select(id => playable[id]).Distinct())
            playlist.Entries.Add(new PlaylistEntry { SongId = songId, Position = position++, AddedAtUtc = now });

        db.Playlists.Add(playlist);
        await db.SaveChangesAsync(ct);
        if (IsLibraryOwner(currentUser, ownerLookup))
            exportQueue.Request();

        var dto = (await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0];
        return Results.Created($"/api/playlists/{playlist.Id}", dto);
    }

    internal static async Task<IResult> PreviewImport(
        HttpRequest request,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        IM3uPlaylistParser parser,
        IM3uTrackMatcher matcher,
        CancellationToken ct)
    {
        if (!request.HasFormContentType)
            return Results.BadRequest(new { message = "Upload a .m3u or .m3u8 file as multipart form data." });

        // Allow modest multipart boundary/header overhead over the 5 MB file cap; the exact 5 MB
        // check is enforced on the uploaded file itself below and inside M3uPlaylistParser.
        const long maxBodyBytes = M3uPlaylistParser.MaxFileSizeBytes + (64 * 1024);
        var bodySizeFeature = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySizeFeature is { IsReadOnly: false })
            bodySizeFeature.MaxRequestBodySize = maxBodyBytes;
        request.HttpContext.Features.Set<IFormFeature>(new FormFeature(request, new FormOptions
        {
            MultipartBodyLengthLimit = maxBodyBytes,
            MemoryBufferThreshold = M3uPlaylistParser.MaxFileSizeBytes,
        }));

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
        {
            return Results.BadRequest(new { message = "Playlist file is too large (maximum 5 MB) or malformed." });
        }

        var file = form.Files.GetFile("file") ?? (form.Files.Count > 0 ? form.Files[0] : null);
        if (file is null)
            return Results.BadRequest(new { message = "Choose a .m3u or .m3u8 playlist file to upload." });

        var fileName = Path.GetFileName(file.FileName ?? string.Empty);
        if (!M3uPlaylistParser.IsSupportedExtension(fileName))
            return Results.BadRequest(new { message = "Only .m3u and .m3u8 playlist files are supported." });

        if (file.Length == 0)
            return Results.BadRequest(new { message = "The uploaded playlist file is empty." });

        if (file.Length > M3uPlaylistParser.MaxFileSizeBytes)
            return Results.BadRequest(new { message = "Playlist file is too large (maximum 5 MB)." });

        M3uParseOutcome parsed;
        await using (var stream = file.OpenReadStream())
        {
            parsed = await parser.ParseAsync(stream, ct);
        }

        if (!parsed.IsSuccess || parsed.Result is null)
            return Results.BadRequest(new { message = parsed.ErrorMessage ?? "Could not parse playlist file." });

        var matchResult = await matcher.MatchAsync(db, scopeResolver, parsed.Result.Entries, ct);
        var suggestedName = DerivePlaylistName(parsed.Result.PlaylistTitle, fileName);

        var response = new PlaylistImportPreviewResponse(
            SuggestedName: suggestedName,
            FileName: fileName,
            TotalEntries: parsed.Result.Entries.Count,
            DuplicateCount: matchResult.DuplicateCount,
            Matched: matchResult.Matched
                .Select(m => new PlaylistImportMatchedTrackDto(
                    m.SongId, m.Title, m.Artist, m.Album, m.DurationSeconds, m.MatchReason, m.SourceIndex))
                .ToList(),
            Unmatched: matchResult.Unmatched
                .Select(u => new PlaylistImportUnmatchedEntryDto(u.SourceIndex, u.DisplayText, u.RawLocation))
                .ToList());

        return Results.Ok(response);
    }

    internal static async Task<IResult> ImportPlaylist(
        ImportPlaylistRequest body,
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
        if (requested.Length == 0)
            return Results.BadRequest(new { message = "Select at least one track to import." });
        if (requested.Length > M3uPlaylistParser.MaxEntries)
            return Results.BadRequest(new { message = $"At most {M3uPlaylistParser.MaxEntries:N0} songs can be imported at once." });

        var scope = await scopeResolver.ResolveAsync(db, ct);
        var playable = await PlaylistTracks.PlayableForCallerAsync(db, scope, requested, ct);

        var orderedUniqueSongIds = requested
            .Where(playable.ContainsKey)
            .Select(id => playable[id])
            .Distinct()
            .ToList();

        if (orderedUniqueSongIds.Count == 0)
            return Results.BadRequest(new { message = "None of the selected tracks are available in your library." });

        var now = DateTime.UtcNow;
        var playlist = new Playlist
        {
            OwnerUserId = currentUser.UserId,
            Name = name,
            ExportToLibrary = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };

        for (var i = 0; i < orderedUniqueSongIds.Count; i++)
        {
            playlist.Entries.Add(new PlaylistEntry
            {
                SongId = orderedUniqueSongIds[i],
                Position = i,
                AddedAtUtc = now,
            });
        }

        db.Playlists.Add(playlist);
        await db.SaveChangesAsync(ct);
        if (IsLibraryOwner(currentUser, ownerLookup))
            exportQueue.Request();

        var dto = (await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0];
        return Results.Created($"/api/playlists/{playlist.Id}", dto);
    }

    private static string DerivePlaylistName(string? playlistTitle, string fileName)
    {
        if (NormalizeName(playlistTitle) is { } fromDirective)
            return fromDirective;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        if (NormalizeName(stem) is { } fromFileName)
            return fromFileName;
        return "Imported Playlist";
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
        var playlist = await db.Playlists.Include(p => p.Entries).FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);

        if (body.Name is not null)
        {
            if (playlist.WishlistSourceId is not null)
                return Results.BadRequest(new { message = "A synced playlist keeps the name of the playlist it follows." });
            var name = NormalizeName(body.Name);
            if (name is null)
                return Results.BadRequest(new { message = "A playlist needs a name." });
            playlist.Name = name;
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
        CancellationToken ct)
    {
        var playlist = await db.Playlists.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);
        if (playlist.WishlistSourceId is not null)
            return Results.BadRequest(new
            {
                message = "A synced playlist goes when its source does: remove the source under Wishlist.",
            });

        var file = playlist.ExportFilePath;
        db.Playlists.Remove(playlist);
        await db.SaveChangesAsync(ct);
        await exporter.RemoveFileAsync(file, ct);
        return Results.Ok(new { message = "Playlist deleted." });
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

        var playlist = await db.Playlists.Include(p => p.Entries).FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);

        var scope = await scopeResolver.ResolveAsync(db, ct);
        var playable = await PlaylistTracks.PlayableForCallerAsync(db, scope, requested, ct);
        if (playable.Count == 0)
            return Results.NotFound(new { message = "Those songs are not in your library." });

        // What already plays, synced tracks included, so a song is never on a playlist twice.
        var current = (await PlaylistProjection.ResolveAsync(db, scope, [playlist], ct))[playlist.Id];
        var present = current.SongIds.ToHashSet();
        present.UnionWith(playlist.Entries.Select(e => e.SongId));

        var now = DateTime.UtcNow;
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
            playlist.Entries.Add(new PlaylistEntry { SongId = songId, Position = position++, AddedAtUtc = now });
            added++;
        }

        if (added > 0)
        {
            playlist.UpdatedAtUtc = now;
            await db.SaveChangesAsync(ct);
            if (IsLibraryOwner(currentUser, ownerLookup))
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
        var playlist = await db.Playlists.Include(p => p.Entries).FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);

        // The client names the song it plays, which for an entry pointing at a since-merged duplicate
        // is the keeper — so match on both.
        var scope = await scopeResolver.ResolveAsync(db, ct);
        var playable = await PlaylistTracks.PlayableForCallerAsync(db, scope, playlist.Entries.Select(e => e.SongId).ToList(), ct);
        var entries = playlist.Entries
            .Where(e => e.SongId == songId || (playable.TryGetValue(e.SongId, out var target) && target == songId))
            .ToList();

        if (entries.Count == 0)
        {
            var current = (await PlaylistProjection.ResolveAsync(db, scope, [playlist], ct))[playlist.Id];
            return current.SongIds.Contains(songId)
                ? Results.BadRequest(new { message = "This song comes from the playlist this one follows; remove it there." })
                : Results.NotFound(new { message = "That song is not on this playlist." });
        }

        foreach (var entry in entries)
            playlist.Entries.Remove(entry);
        playlist.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        if (IsLibraryOwner(currentUser, ownerLookup))
            exportQueue.Request();

        return Results.Ok((await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0]);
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
        var playlist = await db.Playlists.Include(p => p.Entries).FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(id);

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
        if (IsLibraryOwner(currentUser, ownerLookup))
            exportQueue.Request();

        return Results.Ok((await PlaylistProjection.BuildAsync(db, scopeResolver, [playlist], ct))[0]);
    }

    private static string? NormalizeName(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;
        return trimmed.Length > MaxNameLength ? trimmed[..MaxNameLength].Trim() : trimmed;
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
}
