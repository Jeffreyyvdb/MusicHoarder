using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Library;

public sealed class SharedDestinationPathReportTests
{
    private const string SharedPath = "/dest/Artist/2026 - Album/Track.mp3";

    [Fact]
    public async Task Reports_a_path_two_live_rows_hold_with_both_song_ids()
    {
        await using var db = LibraryBuilderServiceTests.CreateDbContext();
        var first = Built("/source/a.mp3", SharedPath);
        var second = Built("/source/b.mp3", SharedPath);
        var alone = Built("/source/c.mp3", "/dest/Artist/2026 - Album/Other.mp3");
        db.Songs.AddRange(first, second, alone);
        await db.SaveChangesAsync();

        var shared = await SharedDestinationPathReport.FindAsync(db, limit: 50);

        var entry = Assert.Single(shared);
        Assert.Equal(SharedPath, entry.DestinationPath);
        Assert.Equal([first.Id, second.Id], entry.SongIds);
    }

    [PostgresFact]
    public async Task Reports_a_shared_path_on_postgres()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var first = Built("/source/a.mp3", SharedPath);
        var second = Built("/source/b.mp3", SharedPath);
        var duplicate = Built("/source/c.mp3", SharedPath);
        db.Songs.AddRange(first, second, Built("/source/d.mp3", "/dest/Artist/2026 - Album/Other.mp3"));
        await db.SaveChangesAsync();
        duplicate.MarkAsDuplicate(first.Id, DuplicateFlagOwner.Detection);
        db.Songs.Add(duplicate);
        await db.SaveChangesAsync();

        var shared = await SharedDestinationPathReport.FindAsync(db, limit: 50);

        var entry = Assert.Single(shared);
        Assert.Equal(SharedPath, entry.DestinationPath);
        Assert.Equal([first.Id, second.Id], entry.SongIds);
    }

    [Fact]
    public async Task Ignores_deleted_duplicate_and_unbuilt_rows()
    {
        await using var db = LibraryBuilderServiceTests.CreateDbContext();
        var keeper = Built("/source/a.mp3", SharedPath);
        db.Songs.Add(keeper);
        await db.SaveChangesAsync();

        var deleted = Built("/source/b.mp3", SharedPath);
        deleted.DeletedAtUtc = DateTime.UtcNow;
        var duplicate = Built("/source/c.mp3", SharedPath);
        duplicate.MarkAsDuplicate(keeper.Id, DuplicateFlagOwner.Detection);
        var unbuiltA = Built("/source/d.mp3", "");
        var unbuiltB = Built("/source/e.mp3", "");
        var neverBuiltA = Built("/source/f.mp3", null);
        var neverBuiltB = Built("/source/g.mp3", null);
        db.Songs.AddRange(deleted, duplicate, unbuiltA, unbuiltB, neverBuiltA, neverBuiltB);
        await db.SaveChangesAsync();

        Assert.Empty(await SharedDestinationPathReport.FindAsync(db, limit: 50));
    }

    [Fact]
    public async Task Stops_at_the_limit()
    {
        await using var db = LibraryBuilderServiceTests.CreateDbContext();
        for (var i = 0; i < 3; i++)
        {
            var path = $"/dest/Artist/2026 - Album/Track {i}.mp3";
            db.Songs.AddRange(Built($"/source/{i}a.mp3", path), Built($"/source/{i}b.mp3", path));
        }
        await db.SaveChangesAsync();

        var shared = await SharedDestinationPathReport.FindAsync(db, limit: 2);

        Assert.Equal(2, shared.Count);
    }

    private static SongMetadata Built(string sourcePath, string? destinationPath)
    {
        var song = LibraryBuilderServiceTests.CreateMatchedSong(sourcePath, 5, libraryBuildStatus: LibraryBuildStatus.Done);
        song.DestinationPath = destinationPath;
        return song;
    }
}
