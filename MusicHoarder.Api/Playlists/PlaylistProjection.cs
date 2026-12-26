using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using static MusicHoarder.Api.Endpoints.PlaylistsEndpoints;

namespace MusicHoarder.Api.Playlists;

/// <summary>
/// What a playlist reads as on the wire: the <see cref="PlaylistDto"/> every <c>/api/playlists</c>
/// route answers with, built from the playlist row, its source and what it plays for the caller
/// (<see cref="PlaylistTracks"/>). Also gives each collected source its playlist row, which is what
/// makes a source-backed playlist listable at all.
/// </summary>
internal static class PlaylistProjection
{
    /// <summary>
    /// The caller's sources and playlists, after giving each collected source its playlist row, so a
    /// source-backed playlist has an id from the moment it can be listed. Both reads go through the
    /// ambient filter, so a caller only ever claims their own sources. Idempotent; a concurrent listing
    /// that got there first is fine (the unique index turns the second insert away).
    /// </summary>
    internal static async Task<(List<Playlist> Playlists, Dictionary<int, WishlistSource> Sources)> LoadWithSourcePlaylistsAsync(
        MusicHoarderDbContext db, Guid userId, CancellationToken ct)
    {
        // Load sources and playlists once each instead of reading both tables twice (ensure + build).
        var sources = await db.WishlistSources.AsNoTracking().ToDictionaryAsync(s => s.Id, ct);
        var playlists = await db.Playlists
            .AsNoTracking()
            .Include(p => p.Collaborators)
            .ToListAsync(ct);

        if (userId != Guid.Empty && sources.Count > 0)
        {
            var linked = playlists
                .Where(p => p.OwnerUserId == userId && p.WishlistSourceId != null)
                .Select(p => p.WishlistSourceId!.Value)
                .ToHashSet();
            var missing = sources.Values.Where(s => !linked.Contains(s.Id)).ToList();
            if (missing.Count > 0)
            {
                await InsertMissingSourcePlaylistsAsync(db, userId, missing, ct);
                playlists = await db.Playlists
                    .AsNoTracking()
                    .Include(p => p.Collaborators)
                    .ToListAsync(ct);
            }
        }

        var regularIds = playlists.Where(p => !p.IsSmart).Select(p => p.Id).ToList();
        if (regularIds.Count > 0)
        {
            var entriesByPlaylist = (await db.PlaylistEntries
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(e => regularIds.Contains(e.PlaylistId))
                .ToListAsync(ct))
                .GroupBy(e => e.PlaylistId)
                .ToDictionary(g => g.Key, g => g.ToList());
            foreach (var p in playlists)
            {
                if (entriesByPlaylist.TryGetValue(p.Id, out var entries))
                    p.Entries = entries;
            }
        }

        return (playlists, sources);
    }

    private static async Task InsertMissingSourcePlaylistsAsync(
        MusicHoarderDbContext db, Guid userId, IReadOnlyList<WishlistSource> missing, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var rows = missing.Select(s => new Playlist
        {
            OwnerUserId = userId,
            Name = s.Name,
            WishlistSourceId = s.Id,
            ExportToLibrary = false,
            CreatedAtUtc = s.CreatedAtUtc == default ? now : s.CreatedAtUtc,
            UpdatedAtUtc = now,
        }).ToList();
        db.Playlists.AddRange(rows);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Another request created them first.
        }
        finally
        {
            foreach (var row in rows)
                db.Entry(row).State = EntityState.Detached;
        }
    }

    internal static async Task<List<PlaylistDto>> BuildAsync(
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        IReadOnlyList<Playlist> playlists,
        CancellationToken ct,
        Dictionary<int, WishlistSource>? preloadedSources = null)
    {
        if (playlists.Count == 0)
            return [];
        var scope = await scopeResolver.ResolveAsync(db, ct);
        var callerId = scope.Slices.FirstOrDefault(s => s.IsSelf)?.GrantorUserId ?? Guid.Empty;
        Dictionary<int, WishlistSource> sources;
        if (preloadedSources is not null)
        {
            sources = new Dictionary<int, WishlistSource>();
            var missingSourceIds = new List<int>();
            foreach (var p in playlists)
            {
                if (p.WishlistSourceId is not { } sid) continue;
                if (preloadedSources.TryGetValue(sid, out var src))
                    sources[sid] = src;
                else
                    missingSourceIds.Add(sid);
            }
            if (missingSourceIds.Count > 0)
            {
                var extra = await db.WishlistSources
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(s => missingSourceIds.Contains(s.Id))
                    .ToListAsync(ct);
                foreach (var src in extra)
                    sources[src.Id] = src;
            }
        }
        else
        {
            sources = await LoadSourcesAsync(db, playlists, ct);
        }
        var resolved = await ResolveAsync(db, scope, playlists, ct, sources);
        var userNames = await LoadUserDisplayNamesAsync(db, playlists, resolved, callerId, ct);
        return playlists
            .Select(p => ToDto(
                p,
                p.WishlistSourceId is { } sid ? sources.GetValueOrDefault(sid) : null,
                resolved[p.Id],
                callerId,
                userNames))
            .ToList();
    }

    internal static async Task<Dictionary<int, ResolvedPlaylistTracks>> ResolveAsync(
        MusicHoarderDbContext db,
        ILibraryScope scope,
        IReadOnlyList<Playlist> playlists,
        CancellationToken ct,
        Dictionary<int, WishlistSource>? sources = null)
    {
        var smart = playlists.Where(p => p.IsSmart).ToList();
        var regular = playlists.Where(p => !p.IsSmart).ToList();
        var resolved = new Dictionary<int, ResolvedPlaylistTracks>(playlists.Count);

        if (regular.Count > 0)
        {
            sources ??= await LoadSourcesAsync(db, regular, ct);
            var refs = await PlaylistTracks.LoadRefsAsync(db, regular, sources, ct);
            var candidates = refs.Values.SelectMany(r => r).Where(r => r.SongId != null).Select(r => r.SongId!.Value).ToList();
            var playable = await PlaylistTracks.PlayableForCallerAsync(db, scope, candidates, ct);
            foreach (var (playlistId, trackRefs) in refs)
                resolved[playlistId] = PlaylistTracks.Resolve(trackRefs, playable);
        }

        if (smart.Count > 0)
        {
            var callerId = scope.Slices.First(s => s.IsSelf).GrantorUserId;
            var smartResolved = await PlaylistTracks.ResolveSmartForScopeAsync(db, scope, callerId, smart, ct);
            foreach (var (playlistId, tracks) in smartResolved)
                resolved[playlistId] = tracks;
        }

        return resolved;
    }

    /// <summary>The playlists' sources — uses IgnoreQueryFilters so shared imported playlists resolve their source metadata.</summary>
    private static async Task<Dictionary<int, WishlistSource>> LoadSourcesAsync(
        MusicHoarderDbContext db, IReadOnlyList<Playlist> playlists, CancellationToken ct)
    {
        var ids = playlists.Where(p => p.WishlistSourceId != null).Select(p => p.WishlistSourceId!.Value).Distinct().ToList();
        if (ids.Count == 0)
            return [];
        return await db.WishlistSources
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, ct);
    }

    private static async Task<Dictionary<Guid, string>> LoadUserDisplayNamesAsync(
        MusicHoarderDbContext db,
        IReadOnlyList<Playlist> playlists,
        Dictionary<int, ResolvedPlaylistTracks> resolved,
        Guid callerId,
        CancellationToken ct)
    {
        var userIds = new HashSet<Guid>();
        foreach (var p in playlists)
        {
            var isCollaborative = IsCollaborativeForCaller(p, callerId);
            if (isCollaborative && p.OwnerUserId != Guid.Empty)
                userIds.Add(p.OwnerUserId);
            foreach (var c in p.Collaborators)
            {
                if (c.UserId != Guid.Empty)
                    userIds.Add(c.UserId);
            }
            if (resolved.TryGetValue(p.Id, out var tracks) && tracks.TrackAddedBy is not null)
            {
                foreach (var uid in tracks.TrackAddedBy.Values)
                {
                    if (uid != Guid.Empty)
                        userIds.Add(uid);
                }
            }
        }
        if (userIds.Count == 0)
            return [];

        var users = await db.Users
            .AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .Select(u => new { u.Id, u.DisplayName, u.Email })
            .ToListAsync(ct);

        return users.ToDictionary(u => u.Id, u => FormatDisplayName(u.DisplayName, u.Email));
    }

    private static bool IsCollaborativeForCaller(Playlist playlist, Guid callerId) =>
        playlist.Collaborators.Count > 0 || (callerId != Guid.Empty && playlist.OwnerUserId != callerId);

    internal static string FormatDisplayName(string? displayName, string? email)
    {
        if (!string.IsNullOrWhiteSpace(displayName))
            return displayName.Trim();
        if (!string.IsNullOrWhiteSpace(email))
        {
            var at = email.IndexOf('@');
            return at > 0 ? email[..at] : email;
        }
        return "Unknown";
    }

    internal static string EffectiveRole(Playlist playlist, Guid callerId)
    {
        if (callerId == Guid.Empty || playlist.OwnerUserId == callerId)
            return "owner";
        var collab = playlist.Collaborators.FirstOrDefault(c => c.UserId == callerId);
        return collab?.Role == PlaylistCollaboratorRole.Editor ? "editor" : "viewer";
    }

    internal static string RoleToString(PlaylistCollaboratorRole role) =>
        role == PlaylistCollaboratorRole.Editor ? "editor" : "viewer";

    private static PlaylistDto ToDto(
        Playlist playlist,
        WishlistSource? source,
        ResolvedPlaylistTracks tracks,
        Guid callerId,
        Dictionary<Guid, string> userNames)
    {
        var isCollaborative = IsCollaborativeForCaller(playlist, callerId);
        string? role = isCollaborative ? EffectiveRole(playlist, callerId) : null;
        string? ownerDisplayName = isCollaborative ? userNames.GetValueOrDefault(playlist.OwnerUserId) : null;
        IReadOnlyList<PlaylistCollaboratorDto>? collaborators = playlist.Collaborators.Count == 0
            ? null
            : playlist.Collaborators
                .OrderBy(c => c.AddedAtUtc)
                .ThenBy(c => c.Id)
                .Select(c => new PlaylistCollaboratorDto(
                    c.UserId,
                    userNames.GetValueOrDefault(c.UserId, "Unknown"),
                    RoleToString(c.Role),
                    c.AddedAtUtc))
                .ToList();

        Dictionary<int, PlaylistTrackContributorDto>? trackContributors = null;
        if (tracks.TrackAddedBy is { Count: > 0 })
        {
            trackContributors = new Dictionary<int, PlaylistTrackContributorDto>(tracks.TrackAddedBy.Count);
            foreach (var (songId, addedById) in tracks.TrackAddedBy)
            {
                if (userNames.TryGetValue(addedById, out var name))
                    trackContributors[songId] = new PlaylistTrackContributorDto(addedById, name);
            }
            if (trackContributors.Count == 0)
                trackContributors = null;
        }

        return new(
            playlist.Id,
            source is not null && !string.IsNullOrWhiteSpace(source.Name) ? source.Name : playlist.Name,
            playlist.Description,
            CoverUrlOf(playlist),
            source is null ? null : ToSourceDto(source),
            tracks.SongIds,
            tracks.AddedSongIds,
            tracks.MissingCount,
            playlist.ExportToLibrary,
            playlist.ExportedAtUtc,
            playlist.CreatedAtUtc,
            playlist.UpdatedAtUtc,
            playlist.IsSmart,
            playlist.IsSmart ? SmartPlaylistSerializer.TryDeserialize(playlist.SmartRulesJson) : null,
            role,
            ownerDisplayName,
            collaborators,
            trackContributors);
    }

    private static string? CoverUrlOf(Playlist playlist) =>
        string.IsNullOrWhiteSpace(playlist.CoverImagePath)
            ? null
            : playlist.CoverUpdatedAtUtc is { } updatedAt
                ? $"/api/playlists/{playlist.Id}/cover?v={updatedAt.Ticks}"
                : $"/api/playlists/{playlist.Id}/cover";

    private static PlaylistSourceDto ToSourceDto(WishlistSource source)
    {
        var (type, url) = source.SourceType switch
        {
            WishlistSourceType.LikedSongs => ("spotifyLiked", "https://open.spotify.com/collection/tracks"),
            WishlistSourceType.Playlist or WishlistSourceType.SpotifyArchivePlaylist => ("spotifyPlaylist", UrlOf("https://open.spotify.com/playlist/", source.SpotifyPlaylistId)),
            WishlistSourceType.DeezerPlaylist => ("deezer", UrlOf("https://www.deezer.com/playlist/", source.DeezerPlaylistId)),
            WishlistSourceType.YouTubePlaylist => ("youtube", UrlOf("https://www.youtube.com/playlist?list=", source.YouTubePlaylistId)),
            WishlistSourceType.ImportedList => ("imported", null),
            _ => ("unknown", null),
        };
        return new PlaylistSourceDto(source.Id, type, source.Name, source.ImageUrl, url, source.AutoSync, source.LastSyncedAtUtc);
    }

    private static string? UrlOf(string prefix, string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : prefix + Uri.EscapeDataString(id);
}
