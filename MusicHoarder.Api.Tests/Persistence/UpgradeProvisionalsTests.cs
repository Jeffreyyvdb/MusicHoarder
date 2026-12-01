using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Persistence;

public class UpgradeProvisionalsTests
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;
    private static readonly Guid Other = Guid.NewGuid();

    [Fact]
    public async Task Only_a_song_at_an_awaiting_ingest_download_of_its_own_owner_is_a_provisional()
    {
        var name = Guid.NewGuid().ToString("N");
        await using var db = CreateDb(name);
        var target = AddSong(db, Owner, "/music/a.mp3");
        var provisional = AddSong(db, Owner, "/downloads/a.flac");
        var otherOwnersFile = AddSong(db, Other, "/downloads/a.flac");
        var finishedDownload = AddSong(db, Owner, "/downloads/b.flac");
        await db.SaveChangesAsync();
        db.UpgradeRequests.AddRange(
            Request(target.Id, UpgradeRequestStatus.AwaitingIngest, "/downloads/a.flac"),
            Request(target.Id, UpgradeRequestStatus.Completed, "/downloads/b.flac"));
        await db.SaveChangesAsync();
        var requests = db.UpgradeRequests.IgnoreQueryFilters();

        var kept = await db.Songs.IgnoreQueryFilters().ExcludingUpgradeProvisionals(requests)
            .Select(s => s.Id).OrderBy(id => id).ToListAsync();
        var held = await db.Songs.IgnoreQueryFilters().OnlyUpgradeProvisionals(requests)
            .Select(s => s.Id).ToListAsync();

        Assert.Equal([target.Id, otherOwnersFile.Id, finishedDownload.Id], kept);
        Assert.Equal([provisional.Id], held);
        Assert.True(await requests.HoldProvisionalAsync(provisional, CancellationToken.None));
        Assert.False(await requests.HoldProvisionalAsync(otherOwnersFile, CancellationToken.None));
        Assert.False(await requests.HoldProvisionalAsync(finishedDownload, CancellationToken.None));
    }

    [Fact]
    public async Task A_save_for_a_song_deleted_meanwhile_is_a_skip()
    {
        var name = Guid.NewGuid().ToString("N");
        await using var db = CreateDb(name);
        var song = AddSong(db, Owner, "/downloads/a.flac");
        await db.SaveChangesAsync();

        // Another worker (the upgrade merge) hard-deletes the row while this context still holds it.
        await using (var other = CreateDb(name))
        {
            other.Songs.Remove(await other.Songs.IgnoreQueryFilters().SingleAsync());
            await other.SaveChangesAsync();
        }
        song.Title = "changed";

        Assert.False(await db.TrySaveUnlessSongsDeletedAsync([song.Id], CancellationToken.None));
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task A_failed_save_while_every_song_still_exists_propagates()
    {
        var name = Guid.NewGuid().ToString("N");
        var failing = new FailingSave();
        await using var db = CreateDb(name, failing);
        var song = AddSong(db, Owner, "/music/a.mp3");
        await db.SaveChangesAsync();
        failing.Armed = true;
        song.Title = "changed";

        await Assert.ThrowsAsync<DbUpdateException>(
            () => db.TrySaveUnlessSongsDeletedAsync([song.Id], CancellationToken.None));
    }

    private sealed class FailingSave : SaveChangesInterceptor
    {
        public bool Armed;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
            => Armed ? throw new DbUpdateException("constraint violated") : ValueTask.FromResult(result);
    }

    private static UpgradeRequest Request(int songId, UpgradeRequestStatus status, string path) => new()
    {
        SongId = songId,
        OwnerUserId = Owner,
        Status = status,
        DownloadedFilePath = path,
    };

    private static SongMetadata AddSong(MusicHoarderDbContext db, Guid owner, string path)
    {
        var song = new SongMetadata
        {
            OwnerUserId = owner,
            SourcePath = path,
            FileName = Path.GetFileName(path),
            Extension = Path.GetExtension(path),
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
        };
        db.Songs.Add(song);
        return song;
    }

    private static MusicHoarderDbContext CreateDb(string name, params IInterceptor[] interceptors)
        => new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(name)
            .AddInterceptors(interceptors)
            .Options);
}
