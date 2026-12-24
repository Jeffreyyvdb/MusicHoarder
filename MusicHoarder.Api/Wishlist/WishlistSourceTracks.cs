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
        var ordered = itemIds.Distinct().ToList();
        var rows = await db.WishlistSourceTracks
            .IgnoreQueryFilters()
            .Where(t => t.WishlistSourceId == source.Id)
            .OrderBy(t => t.Position)
            .ToListAsync(ct);

        for (var i = 0; i < ordered.Count; i++)
        {
            if (i < rows.Count)
            {
                rows[i].Position = i;
                rows[i].WishlistItemId = ordered[i];
            }
            else
            {
                db.WishlistSourceTracks.Add(new WishlistSourceTrack
                {
                    WishlistSourceId = source.Id,
                    Position = i,
                    WishlistItemId = ordered[i],
                });
            }
        }
        if (rows.Count > ordered.Count)
            db.WishlistSourceTracks.RemoveRange(rows.Skip(ordered.Count));

        source.TracksRecordedAtUtc ??= DateTime.UtcNow;
        return await db.SaveChangesAsync(ct) > 0;
    }
}
