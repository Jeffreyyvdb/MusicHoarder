using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Wishlist;

/// <summary>Writes a source's <see cref="WishlistSourceTrack"/> rows, for a sync and for an import.</summary>
internal static class WishlistSourceTracks
{
    /// <summary>
    /// Records the remote list's tracks, in order, as the source's <see cref="WishlistSourceTrack"/>
    /// rows (a track listed twice keeps its first place). Rows are reused by position, so an unchanged
    /// list writes nothing and a track appended at the end is one insert. False when nothing was written.
    /// </summary>
    public static async Task<bool> RecordAsync(
        MusicHoarderDbContext db, WishlistSource source, IReadOnlyList<int> itemIds, CancellationToken ct)
    {
        var rows = await db.WishlistSourceTracks
            .IgnoreQueryFilters()
            .Where(t => t.WishlistSourceId == source.Id)
            .OrderBy(t => t.Position)
            .ToListAsync(ct);

        Stage(db, source, rows, itemIds);
        return await db.SaveChangesAsync(ct) > 0;
    }

    /// <summary>
    /// Stages updates, inserts, and removals of <see cref="WishlistSourceTrack"/> rows for <paramref name="source"/>
    /// from its preloaded <paramref name="existingRows"/> (ordered by <see cref="WishlistSourceTrack.Position"/>)
    /// without calling <see cref="DbContext.SaveChangesAsync(CancellationToken)"/>.
    /// Returns <c>true</c> if any row or <see cref="WishlistSource.TracksRecordedAtUtc"/> changed.
    /// </summary>
    public static bool Stage(
        MusicHoarderDbContext db,
        WishlistSource source,
        List<WishlistSourceTrack> existingRows,
        IReadOnlyList<int> itemIds)
    {
        var ordered = itemIds.Distinct().ToList();
        var changed = false;

        for (var i = 0; i < ordered.Count; i++)
        {
            if (i < existingRows.Count)
            {
                if (existingRows[i].Position != i)
                {
                    existingRows[i].Position = i;
                    changed = true;
                }
                if (existingRows[i].WishlistItemId != ordered[i])
                {
                    existingRows[i].WishlistItemId = ordered[i];
                    changed = true;
                }
            }
            else
            {
                var added = new WishlistSourceTrack
                {
                    WishlistSourceId = source.Id,
                    Position = i,
                    WishlistItemId = ordered[i],
                };
                db.WishlistSourceTracks.Add(added);
                existingRows.Add(added);
                changed = true;
            }
        }

        if (existingRows.Count > ordered.Count)
        {
            db.WishlistSourceTracks.RemoveRange(existingRows.Skip(ordered.Count));
            existingRows.RemoveRange(ordered.Count, existingRows.Count - ordered.Count);
            changed = true;
        }

        if (source.TracksRecordedAtUtc is null)
        {
            source.TracksRecordedAtUtc = DateTime.UtcNow;
            changed = true;
        }

        return changed;
    }
}
