using Microsoft.EntityFrameworkCore;

namespace MusicHoarder.Api.Persistence;

public static class VanishedRowSaves
{
    /// <summary>
    /// Saves, leaving out any row another writer removed first, or that belongs to an account deleted
    /// meanwhile (<see cref="DeletedAccountGuard"/>), so one of them does not undo the rest of the save.
    /// </summary>
    public static async Task SaveSkippingVanishedRowsAsync(this MusicHoarderDbContext db, CancellationToken ct)
    {
        // Postgres names one vanished row per failed save, so this goes round once per such row.
        // It ends because every round takes at least one tracked row out.
        while (true)
        {
            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                return;
            }
            catch (DbUpdateConcurrencyException ex) when (ex.Entries.Count > 0)
            {
                foreach (var entry in ex.Entries) entry.State = EntityState.Detached;
            }
        }
    }
}
