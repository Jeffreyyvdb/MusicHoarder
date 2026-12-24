using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Navidrome;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Sync;

namespace MusicHoarder.Api.Library;

/// <summary>
/// Gives the song that replaces a reported one (<see cref="SongReportService"/>) what its owner did with the
/// old one: the like with its date, the plays and skips, and the places in their own playlists.
/// <para>
/// A replacement arrives in several ways: a fresh download, a stored file, a song the library already had, or
/// another request for the track. All of them end in a request that names the reported song
/// (<see cref="WishlistItem.ReplacesSongId"/>) and is linked to a live one, so this looks for those rather
/// than being called from each. The state waits on the removed song's row until then. It is taken off that
/// row in the same transaction, so a second run finds nothing left to add.
/// </para>
/// <para>
/// Only the owner's own state moves. Somebody the library is shared with keeps their like and playlist entry
/// on the old song, where nothing shows it: they did not ask for this recording. A play keeps the title it was
/// heard under, and queued scrobbles are not touched, so nothing is scrobbled twice. Share links and the
/// remembered queue stay with the old song as well.
/// </para>
/// </summary>
public sealed class ReplacedSongState(
    MusicHoarderDbContext db,
    INavidromeLikeEnqueuer navidrome,
    ITrackSyncEnqueuer trackSync,
    ISpotifyLikeMirrorTrigger spotifyLikes,
    SpotifyLikeSweepGate spotifySweep,
    LibraryPlaylistExportQueue playlistExport,
    ILogger<ReplacedSongState> logger)
{
    private sealed record Arrival(int ItemId, Guid OwnerId, int OldSongId, int LinkedSongId);

    private sealed record Moved(int SongId, bool LikeChanged, bool PlaylistsChanged);

    /// <summary>
    /// Moves the state of every replaced song whose replacement is in the library, of one account or of all.
    /// A move that fails is logged and tried again on the next call, and so is one that finds a Spotify sweep
    /// running. A report of one account's song (<paramref name="ownerId"/>) cannot wait for that and goes ahead.
    /// </summary>
    public async Task MoveArrivedAsync(CancellationToken ct, Guid? ownerId = null)
    {
        var arrivals = await db.WishlistItems
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(w => w.ReplacesSongId != null && w.DownloadedSongId != null
                && (ownerId == null || w.OwnerUserId == ownerId)
                && db.Songs.IgnoreQueryFilters().Any(s =>
                    s.Id == w.DownloadedSongId && s.OwnerUserId == w.OwnerUserId && s.DeletedAtUtc == null))
            .OrderBy(w => w.Id)
            .Select(w => new Arrival(w.Id, w.OwnerUserId, w.ReplacesSongId!.Value, w.DownloadedSongId!.Value))
            .ToListAsync(ct);

        foreach (var arrival in arrivals)
        {
            using var turn = LibraryOwner.Owns(arrival.OwnerId) ? spotifySweep.TryEnter() : null;
            if (turn is null && ownerId is null && LibraryOwner.Owns(arrival.OwnerId))
                continue;
            try
            {
                await MoveAsync(arrival, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A playlist edited, or an account deleted, at the same moment.
                db.ChangeTracker.Clear();
                logger.LogWarning(ex, "Could not move the state of replaced song {OldSongId} to {SongId} yet",
                    arrival.OldSongId, arrival.LinkedSongId);
            }
        }
    }

    private async Task MoveAsync(Arrival arrival, CancellationToken ct)
    {
        // A copy that is a duplicate is not shown: the song that stands for it gets the state.
        var targetId = (await PlaylistTracks.PlayableForOwnerAsync(db, arrival.OwnerId, [arrival.LinkedSongId], ct))
            .GetValueOrDefault(arrival.LinkedSongId, arrival.LinkedSongId);

        var moved = await db.WithSongsLockedAsync(
            [arrival.OldSongId, targetId], () => MoveLockedAsync(arrival, targetId, ct), ct);
        if (moved is null)
            return;

        if (moved.LikeChanged)
        {
            navidrome.TryEnqueue(moved.SongId, arrival.OwnerId);
            trackSync.TryEnqueue(moved.SongId, arrival.OwnerId);
            spotifyLikes.Wake(arrival.OwnerId);
        }
        if (moved.PlaylistsChanged && LibraryOwner.Owns(arrival.OwnerId))
            playlistExport.Request();
        logger.LogInformation("Moved the state of replaced song {OldSongId} to {SongId}", arrival.OldSongId, moved.SongId);
    }

    private async Task<Moved?> MoveLockedAsync(Arrival arrival, int targetId, CancellationToken ct)
    {
        // Everything is read under the lock, and again when the transaction is retried.
        db.ChangeTracker.Clear();
        var requests = await db.WishlistItems.IgnoreQueryFilters()
            .Where(w => w.OwnerUserId == arrival.OwnerId && w.ReplacesSongId == arrival.OldSongId)
            .ToListAsync(ct);
        var target = await OwnSong(arrival.OwnerId, targetId).FirstOrDefaultAsync(s => s.DeletedAtUtc == null, ct);
        if (target is null || !requests.Any(w => w.Id == arrival.ItemId && w.DownloadedSongId == arrival.LinkedSongId))
            return null;

        // A scan can bring the reported song itself back. It then keeps its state.
        var old = await OwnSong(arrival.OwnerId, arrival.OldSongId).FirstOrDefaultAsync(s => s.DeletedAtUtc != null, ct);
        Moved? moved = null;
        if (old is not null)
        {
            var likeChanged = MoveLikeAndPlays(old, target);
            likeChanged |= await MoveSpotifyLikeAsync(old, target, ct);
            await MoveHistoryAsync(old, target, ct);
            moved = new Moved(target.Id, likeChanged, await MovePlaylistEntriesAsync(old, target, ct));
        }

        // The other requests for the track may deliver later. They follow the state to where it is now, in
        // case that song is reported too.
        foreach (var request in requests)
            request.ReplacesSongId = old is null || request.DownloadedSongId is not null ? null : target.Id;

        await db.SaveChangesAsync(ct);
        return moved;
    }

    private IQueryable<SongMetadata> OwnSong(Guid ownerId, int songId) =>
        db.Songs.IgnoreQueryFilters().Where(s => s.Id == songId && s.OwnerUserId == ownerId);

    /// <returns>Whether the target became liked.</returns>
    private static bool MoveLikeAndPlays(SongMetadata old, SongMetadata target)
    {
        var becameLiked = !target.IsLiked && old.IsLiked;
        if (old.LikedAtUtc is { } liked && !(target.LikedAtUtc <= liked))
            target.LikedAtUtc = liked;
        target.PlayCount += old.PlayCount;
        if (old.LastPlayedAtUtc is { } played && !(target.LastPlayedAtUtc >= played))
            target.LastPlayedAtUtc = played;

        old.LikedAtUtc = null;
        old.PlayCount = 0;
        old.LastPlayedAtUtc = null;
        return becameLiked;
    }

    /// <summary>
    /// Moves what Spotify holds for the old song. Without it the new song's like would be saved again, perhaps
    /// as another release, and a later unlike would not find the track the old like saved. A target that Spotify
    /// already holds as liked keeps its own row.
    /// </summary>
    private async Task<bool> MoveSpotifyLikeAsync(SongMetadata old, SongMetadata target, CancellationToken ct)
    {
        var rows = await db.SpotifyLikeMirrors.IgnoreQueryFilters()
            .Where(m => m.OwnerUserId == old.OwnerUserId && (m.SongId == old.Id || m.SongId == target.Id))
            .ToListAsync(ct);
        static bool HoldsLike(SpotifyLikeMirror? row) => row is { LastSyncedLiked: true } or { PendingLiked: not null };

        var from = rows.Find(m => m.SongId == old.Id);
        var own = rows.Find(m => m.SongId == target.Id);
        if (!HoldsLike(from) || HoldsLike(own))
            return false;

        if (own is not null)
            db.SpotifyLikeMirrors.Remove(own);
        from!.SongId = target.Id;
        return true;
    }

    private async Task MoveHistoryAsync(SongMetadata old, SongMetadata target, CancellationToken ct)
    {
        foreach (var play in await db.ListeningEvents.IgnoreQueryFilters()
            .Where(e => e.UserId == old.OwnerUserId && e.SongId == old.Id).ToListAsync(ct))
            play.SongId = target.Id;
        // With the plays, because the listening stats weigh one against the other per song.
        foreach (var skip in await db.SongSkips.IgnoreQueryFilters()
            .Where(e => e.UserId == old.OwnerUserId && e.SongId == old.Id).ToListAsync(ct))
            skip.SongId = target.Id;
    }

    private async Task<bool> MovePlaylistEntriesAsync(SongMetadata old, SongMetadata target, CancellationToken ct)
    {
        var entries = await db.PlaylistEntries.IgnoreQueryFilters()
            .Include(e => e.Playlist)
            .Where(e => e.Playlist.OwnerUserId == old.OwnerUserId && (e.SongId == old.Id || e.SongId == target.Id))
            .ToListAsync(ct);
        var alreadyOn = entries.Where(e => e.SongId == target.Id).Select(e => e.PlaylistId).ToHashSet();
        var leaving = entries.Where(e => e.SongId == old.Id).ToList();
        foreach (var entry in leaving)
        {
            entry.Playlist.UpdatedAtUtc = DateTime.UtcNow;
            if (alreadyOn.Contains(entry.PlaylistId))
                db.PlaylistEntries.Remove(entry);
            else
                entry.SongId = target.Id;
        }
        return leaving.Count > 0;
    }
}
