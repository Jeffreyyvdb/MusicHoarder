using Microsoft.EntityFrameworkCore;

namespace MusicHoarder.Api.Persistence;

/// <summary>
/// Populates <see cref="SongMetadata.NormalizedArtistKey"/>,
/// <see cref="SongMetadata.NormalizedAlbumKey"/>,
/// <see cref="SongMetadata.NormalizedArtistCredits"/>,
/// <see cref="SongMetadata.NormalizedTitleKey"/>,
/// <see cref="SongMetadata.NormalizedFileName"/>, and
/// <see cref="SongMetadata.NormalizedDestinationFileName"/> on rows created before those columns existed.
/// Runs at startup after migrations in keyset-paged batches; a no-op once every row has all keys.
/// </summary>
public static class SongNormalizedAlbumKeysBackfill
{
    public const int DefaultBatchSize = 500;

    /// <returns>The number of song rows backfilled.</returns>
    public static async Task<int> BackfillAsync(
        MusicHoarderDbContext db,
        int batchSize = DefaultBatchSize,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        var updated = 0;
        var lastId = 0;

        while (true)
        {
            var batch = await db.Songs
                .IgnoreQueryFilters()
                .Where(s => s.Id > lastId && (
                    s.NormalizedArtistKey == null
                    || s.NormalizedAlbumKey == null
                    || s.NormalizedArtistCredits == null
                    || s.NormalizedTitleKey == null
                    || s.NormalizedFileName == null
                    || (s.DestinationPath != null && s.DestinationPath.Trim() != "" && s.NormalizedDestinationFileName == null)))
                .OrderBy(s => s.Id)
                .Take(batchSize)
                .ToListAsync(ct);

            if (batch.Count == 0)
                break;

            foreach (var song in batch)
                song.RefreshNormalizedAlbumKeys();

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
