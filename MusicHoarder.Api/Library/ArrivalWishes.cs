using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Navidrome;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Sync;

namespace MusicHoarder.Api.Library;

/// <summary>
/// What a person did with a song the library does not have yet: liked it, or put it on a playlist. Both need
/// a song row, so they wait on the request (<see cref="WishlistItem.LikeOnArrivalAtUtc"/> and
/// <see cref="WishlistItemPlaylist"/>) and are given to the song the request ends up linked to. They are taken
/// off the request in the same transaction, so a second run finds nothing left to do.
/// </summary>
public sealed class ArrivalWishes(
    MusicHoarderDbContext db,
    INavidromeLikeEnqueuer navidrome,
    ITrackSyncEnqueuer trackSync,
    ISpotifyLikeMirrorTrigger spotifyLikes,
    LibraryPlaylistExportQueue playlistExport,
    ILogger<ArrivalWishes> logger)
{
    private sealed record Arrival(int ItemId, Guid OwnerId, int LinkedSongId);

    private sealed record Granted(bool LikeChanged, bool ExportChanged);

    /// <summary>
    /// Notes the wishes on one of the caller's requests. An earlier like keeps its date and a playlist is noted
    /// once, so asking again changes nothing.
    /// </summary>
    public async Task KeepAsync(int itemId, bool like, int? playlistId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (like)
        {
            var item = await db.WishlistItems.FirstAsync(w => w.Id == itemId, ct);
            item.LikeOnArrivalAtUtc ??= now;
        }
        if (playlistId is { } id
            && !await db.WishlistItemPlaylists.AnyAsync(p => p.WishlistItemId == itemId && p.PlaylistId == id, ct))
            db.WishlistItemPlaylists.Add(new WishlistItemPlaylist { WishlistItemId = itemId, PlaylistId = id, AddedAtUtc = now });

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Grants the wishes of every request whose song is in the library, of one account or of all. One that
    /// fails is logged and tried again on the next call.
    /// </summary>
    public async Task GrantArrivedAsync(CancellationToken ct, Guid? ownerId = null)
    {
        var arrivals = await db.WishlistItems
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(w => w.DownloadedSongId != null
                && (ownerId == null || w.OwnerUserId == ownerId)
                && (w.LikeOnArrivalAtUtc != null
                    || db.WishlistItemPlaylists.IgnoreQueryFilters().Any(p => p.WishlistItemId == w.Id))
                && db.Songs.IgnoreQueryFilters().Any(s =>
                    s.Id == w.DownloadedSongId && s.OwnerUserId == w.OwnerUserId && s.DeletedAtUtc == null))
            // Songs put on one playlist arrive in the order they were put there.
            .OrderBy(w => db.WishlistItemPlaylists.IgnoreQueryFilters()
                .Where(p => p.WishlistItemId == w.Id).Min(p => (DateTime?)p.AddedAtUtc))
            .ThenBy(w => w.Id)
            .Select(w => new Arrival(w.Id, w.OwnerUserId, w.DownloadedSongId!.Value))
            .ToListAsync(ct);

        foreach (var arrival in arrivals)
        {
            try
            {
                await GrantAsync(arrival, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A playlist edited, or an account deleted, at the same moment.
                db.ChangeTracker.Clear();
                logger.LogWarning(ex, "Could not like or file song {SongId} for request {ItemId} yet",
                    arrival.LinkedSongId, arrival.ItemId);
            }
        }
    }

    private async Task GrantAsync(Arrival arrival, CancellationToken ct)
    {
        // A copy that is a duplicate is not shown: the song that stands for it is the one liked.
        var targetId = (await PlaylistTracks.PlayableForOwnerAsync(db, arrival.OwnerId, [arrival.LinkedSongId], ct))
            .GetValueOrDefault(arrival.LinkedSongId, arrival.LinkedSongId);

        var granted = await db.WithSongsLockedAsync([targetId], () => GrantLockedAsync(arrival, targetId, ct), ct, account: arrival.OwnerId);
        if (granted is null)
            return;

        if (granted.LikeChanged)
        {
            navidrome.TryEnqueue(targetId, arrival.OwnerId);
            trackSync.TryEnqueue(targetId, arrival.OwnerId);
            spotifyLikes.Wake(arrival.OwnerId);
        }
        if (granted.ExportChanged)
            playlistExport.Request();
    }

    private async Task<Granted?> GrantLockedAsync(Arrival arrival, int targetId, CancellationToken ct)
    {
        // Everything is read under the locks, and again when the transaction is retried. The request's row is
        // locked too: a like withdrawn at this moment is either gone here or already on the song.
        db.ChangeTracker.Clear();
        if (db.Database.IsRelational())
            await db.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM \"WishlistItems\" WHERE \"Id\" = {arrival.ItemId} FOR UPDATE", ct);

        var item = await db.WishlistItems.IgnoreQueryFilters()
            .FirstOrDefaultAsync(w => w.Id == arrival.ItemId && w.DownloadedSongId == arrival.LinkedSongId, ct);
        var target = await db.Songs.IgnoreQueryFilters()
            .FirstOrDefaultAsync(s => s.Id == targetId && s.OwnerUserId == arrival.OwnerId && s.DeletedAtUtc == null, ct);
        if (item is null || target is null)
            return null;

        // The right to like songs may have been taken away since. The playlists ask for no such right.
        var owner = await db.Users.AsNoTracking().Where(u => u.Id == arrival.OwnerId)
            .Select(u => new { u.Role, u.Capabilities }).FirstOrDefaultAsync(ct);
        var mayLike = owner is not null
            && CapabilityDefaults.Effective(owner.Role, owner.Capabilities).HasFlag(Capability.TrackListening);
        var likeChanged = mayLike && item.LikeOnArrivalAtUtc is not null && !target.IsLiked;
        if (likeChanged)
            target.LikedAtUtc = item.LikeOnArrivalAtUtc;
        item.LikeOnArrivalAtUtc = null;

        var exportChanged = false;
        var wishes = await db.WishlistItemPlaylists.IgnoreQueryFilters()
            .Include(p => p.Playlist).ThenInclude(p => p.Entries)
            .Include(p => p.Playlist).ThenInclude(p => p.Collaborators)
            .AsSplitQuery()
            .Where(p => p.WishlistItemId == item.Id)
            .ToListAsync(ct);
        foreach (var wish in wishes)
        {
            db.WishlistItemPlaylists.Remove(wish);
            var playlist = wish.Playlist;
            // It may have been made a smart playlist since, which takes no songs by hand, or no longer be shared.
            if (!playlist.TracksEditableBy(arrival.OwnerId) || playlist.IsSmart || playlist.Entries.Any(e => e.SongId == targetId))
                continue;
            var now = DateTime.UtcNow;
            playlist.Entries.Add(new PlaylistEntry
            {
                SongId = targetId,
                Position = playlist.Entries.Count == 0 ? 0 : playlist.Entries.Max(e => e.Position) + 1,
                AddedByUserId = arrival.OwnerId,
                AddedAtUtc = now,
            });
            playlist.UpdatedAtUtc = now;
            exportChanged |= LibraryOwner.Owns(arrival.OwnerId)
                || (playlist.ExportToLibrary && LibraryOwner.Owns(playlist.OwnerUserId));
        }

        await db.SaveChangesAsync(ct);
        return new Granted(likeChanged, exportChanged);
    }
}
