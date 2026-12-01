using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Library;

/// <summary>
/// Deletes a song from a second context just before the armed context's next save, as a dedup
/// action or an upgrade merge does while a self-heal is between loading songs and saving them, and
/// fails that save the way Postgres does: the audit rows for the deleted song violate
/// <c>FK_SongMetadataChanges_Songs_SongId</c> and the save's transaction writes nothing. (The in-memory
/// provider enforces no foreign keys and is not atomic, so it cannot produce that failure itself.)
/// </summary>
internal sealed class SongDeletedBeforeSave(DbContextOptions<MusicHoarderDbContext> otherOptions) : SaveChangesInterceptor
{
    private int? _songId;

    public static (MusicHoarderDbContext Db, SongDeletedBeforeSave Deleter) NewContext()
    {
        var name = Guid.NewGuid().ToString("N");
        var deleter = new SongDeletedBeforeSave(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(name).Options);
        var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(name)
                .AddInterceptors(deleter)
                .Options);
        return (db, deleter);
    }

    /// <summary>Delete <paramref name="songId"/> before the next save, once.</summary>
    public void Arm(int songId) => _songId = songId;

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (_songId is int id)
        {
            _songId = null;
            await using var other = new MusicHoarderDbContext(otherOptions);
            other.Songs.Remove(await other.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == id, cancellationToken));
            await other.SaveChangesAsync(cancellationToken);
            throw new DbUpdateException(
                "23503: insert or update on table \"SongMetadataChanges\" violates foreign key constraint \"FK_SongMetadataChanges_Songs_SongId\"");
        }
        return result;
    }
}
