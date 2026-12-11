using Microsoft.EntityFrameworkCore;

namespace MusicHoarder.Api.Persistence;

/// <summary>
/// Saves that may race a song row's hard delete (an upgrade's provisional row is removed by the merge
/// sweep while another stage still holds it). A save that fails because its song is gone is a skip,
/// not an error: whatever it would have written described a row that no longer exists.
/// </summary>
public static class SongRowSaves
{
    /// <summary>
    /// Saves, and returns false instead of throwing when the save failed and the row of any of
    /// <paramref name="songIds"/> no longer exists. A failure while every song still exists is a real
    /// one and propagates.
    /// </summary>
    public static async Task<bool> TrySaveUnlessSongsDeletedAsync(
        this MusicHoarderDbContext db, IReadOnlyCollection<int> songIds, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            var existing = await db.Songs
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(s => songIds.Contains(s.Id))
                .CountAsync(ct);
            if (existing == songIds.Distinct().Count())
                throw;
            // Leave nothing staged: a later save on this context must not retry the failed writes.
            db.ChangeTracker.Clear();
            return false;
        }
    }
}
