using Microsoft.EntityFrameworkCore;

namespace MusicHoarder.Api.Persistence;

/// <summary>
/// Populates <see cref="SongMetadata.NormalizedIsrc"/> and <see cref="WishlistItem.NormalizedIsrc"/>
/// on rows created before those columns existed. Runs at startup after migrations in keyset-paged
/// batches; a no-op once every row with a non-blank <c>Isrc</c> has its normalized key populated.
/// </summary>
public static class NormalizedIsrcBackfill
{
    public const int DefaultBatchSize = 500;

    /// <returns>The total number of song and wishlist rows backfilled.</returns>
    public static async Task<int> BackfillAsync(
        MusicHoarderDbContext db,
        int batchSize = DefaultBatchSize,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        var updatedSongs = await BackfillSongsAsync(db, batchSize, ct);
        var updatedWishlistItems = await BackfillWishlistItemsAsync(db, batchSize, ct);
        return updatedSongs + updatedWishlistItems;
    }

    private static async Task<int> BackfillSongsAsync(
        MusicHoarderDbContext db, int batchSize, CancellationToken ct)
    {
        var updated = 0;
        var lastId = 0;

        while (true)
        {
            var batch = await db.Songs
                .IgnoreQueryFilters()
                .Where(s => s.Id > lastId && s.Isrc != null && s.Isrc.Trim() != "" && s.NormalizedIsrc == null)
                .OrderBy(s => s.Id)
                .Take(batchSize)
                .ToListAsync(ct);

            if (batch.Count == 0)
                break;

            foreach (var song in batch)
                song.RefreshNormalizedIsrc();

            await db.SaveChangesAsync(ct);
            updated += batch.Count;
            lastId = batch[^1].Id;
            db.ChangeTracker.Clear();

            if (batch.Count < batchSize)
                break;
        }

        return updated;
    }

    private static async Task<int> BackfillWishlistItemsAsync(
        MusicHoarderDbContext db, int batchSize, CancellationToken ct)
    {
        var updated = 0;
        var lastId = 0;

        while (true)
        {
            var batch = await db.WishlistItems
                .IgnoreQueryFilters()
                .Where(w => w.Id > lastId && w.Isrc != null && w.Isrc.Trim() != "" && w.NormalizedIsrc == null)
                .OrderBy(w => w.Id)
                .Take(batchSize)
                .ToListAsync(ct);

            if (batch.Count == 0)
                break;

            foreach (var item in batch)
                item.RefreshNormalizedIsrc();

            await db.SaveChangesAsync(ct);
            updated += batch.Count;
            lastId = batch[^1].Id;
            db.ChangeTracker.Clear();

            if (batch.Count < batchSize)
                break;
        }

        return updated;
    }
}
