using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

/// <summary>What a self-heal save left out because the songs it touched were deleted meanwhile.</summary>
public sealed record VanishedSongs(int Songs, int Requeued, int Changes);

/// <summary>
/// The save the self-heals share. A heal loads songs, edits them and audits each edit as a
/// <see cref="SongMetadataChange"/>; between that load and the save a dedup action or a quality-upgrade
/// merge can delete one of those songs, and the save then fails on <c>FK_SongMetadataChanges_Songs_SongId</c>
/// (or on updating a row that is gone). Rather than lose the whole pass, the songs that are gone are
/// dropped from the save with their audit rows, and the rest is saved again.
/// </summary>
public static class SelfHealSave
{
    public static async Task<VanishedSongs> SaveSkippingVanishedSongsAsync(
        MusicHoarderDbContext db, ILogger logger, CancellationToken ct)
    {
        var songs = 0;
        var requeued = 0;
        var changes = 0;
        while (true)
        {
            try
            {
                await db.SaveChangesAsync(ct);
                return new VanishedSongs(songs, requeued, changes);
            }
            catch (DbUpdateException)
            {
                var pending = db.ChangeTracker.Entries<SongMetadata>()
                    .Where(e => e.State == EntityState.Modified)
                    .Select(e => e.Entity.Id)
                    .Concat(db.ChangeTracker.Entries<SongMetadataChange>()
                        .Where(e => e.State == EntityState.Added)
                        .Select(e => e.Entity.SongId))
                    .ToHashSet();
                var present = await db.Songs
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(s => pending.Contains(s.Id))
                    .Select(s => s.Id)
                    .ToListAsync(ct);
                var gone = pending.Except(present).ToHashSet();
                // Every pending song still exists: the failure is something else, and not ours to hide.
                if (gone.Count == 0)
                    throw;

                // Audit rows first: detaching a song can take its tracked audit rows with it.
                foreach (var entry in db.ChangeTracker.Entries<SongMetadataChange>()
                             .Where(e => e.State == EntityState.Added && gone.Contains(e.Entity.SongId)).ToList())
                {
                    entry.State = EntityState.Detached;
                    changes++;
                }

                foreach (var entry in db.ChangeTracker.Entries<SongMetadata>()
                             .Where(e => gone.Contains(e.Entity.Id)).ToList())
                {
                    if (entry.OriginalValues.GetValue<LibraryBuildStatus>(nameof(SongMetadata.LibraryBuildStatus)) == LibraryBuildStatus.Done
                        && entry.Entity.LibraryBuildStatus != LibraryBuildStatus.Done)
                        requeued++;
                    entry.State = EntityState.Detached;
                }

                songs += gone.Count;
                logger.LogInformation(
                    "Self-heal skipped {Count} songs deleted while it ran: {SongIds}",
                    gone.Count, gone.Order().ToList());
            }
        }
    }
}
