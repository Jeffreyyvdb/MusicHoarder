using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Library;

public class DedupActionHistoryServiceTests
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;

    [Fact]
    public async Task List_GroupsChangesIntoActionBatches_NewestFirst()
    {
        await using var db = NewContext();
        db.Songs.AddRange(Song(1, "/a/1.mp3"), Song(2, "/a/2.mp3"));
        var earlier = new DateTime(2026, 8, 2, 10, 0, 0, DateTimeKind.Utc);
        var later = new DateTime(2026, 8, 2, 11, 0, 0, DateTimeKind.Utc);
        db.SongMetadataChanges.AddRange(
            Change(1, "Artist", "JAYZ", "JAY-Z", "artist-merge", earlier),
            Change(2, "Artist", "Jaÿ-z", "JAY-Z", "artist-merge", earlier),
            Change(1, "Album", "Blueprint 3", "The Blueprint 3", "album-merge", later));
        await db.SaveChangesAsync();

        var actions = await Service(db).ListAsync();

        Assert.Equal(2, actions.Count);
        Assert.Equal("album-merge", actions[0].Source);
        Assert.Equal(1, actions[0].SongCount);
        Assert.Equal("artist-merge", actions[1].Source);
        Assert.Equal(2, actions[1].SongCount);
        Assert.Equal(2, actions[1].ChangeCount);
        Assert.Contains(actions[1].Highlights, h => h.Contains("JAY-Z"));
        Assert.True(actions[1].Revertible);
    }

    [Fact]
    public async Task List_MarksHealBatchesNonRevertible()
    {
        await using var db = NewContext();
        db.Songs.Add(Song(1, "/a/1.mp3"));
        db.SongMetadataChanges.Add(
            Change(1, "AlbumArtist", "Kanye west", "Kanye West", "album-identity-heal", DateTime.UtcNow));
        await db.SaveChangesAsync();

        var action = Assert.Single(await Service(db).ListAsync());
        Assert.False(action.Revertible);
        Assert.False(action.Reverted);
    }

    [Fact]
    public async Task List_FrequentHeals_DoNotBuryAnOlderMerge()
    {
        // An oscillating heal writes a batch every few minutes. The merge that set it off must stay
        // listed (and revertible) however many heal batches came after it.
        await using var db = NewContext();
        db.Songs.Add(Song(1, "/a/1.mp3"));
        var merge = new DateTime(2026, 8, 3, 19, 57, 0, DateTimeKind.Utc);
        db.SongMetadataChanges.Add(Change(1, "AlbumArtist", "Internet Money", "Juice WRLD", "artist-merge", merge));
        for (var i = 1; i <= 6000; i++)
        {
            var (from, to) = i % 2 == 0 ? ("Halsey", "Juice WRLD") : ("Juice WRLD", "Halsey");
            db.SongMetadataChanges.Add(Change(1, "AlbumArtist", from, to, "album-identity-heal", merge.AddMinutes(5 * i)));
        }
        await db.SaveChangesAsync();

        var actions = await Service(db).ListAsync(take: 20);

        var mergeAction = Assert.Single(actions, a => a.Source == "artist-merge");
        Assert.True(mergeAction.Revertible);
        Assert.Equal(3, actions.Count(a => a.Source == "album-identity-heal"));
        Assert.Equal(actions.OrderByDescending(a => a.CreatedAtUtc).ToList(), actions);
    }

    [Fact]
    public async Task Revert_ArtistMerge_RestoresFields_RemovesAliases_RequeuesBuilt()
    {
        await using var db = NewContext();
        var stamp = new DateTime(2026, 8, 2, 12, 0, 0, DateTimeKind.Utc);
        var built = Song(1, "/a/1.mp3");
        built.Artist = "JAY-Z";
        built.AlbumArtist = "JAY-Z";
        built.MarkBuildDone("/dest/JAY-Z/x.mp3");
        var pending = Song(2, "/a/2.mp3");
        pending.Artist = "JAY-Z";
        db.Songs.AddRange(built, pending);
        db.SongMetadataChanges.AddRange(
            Change(1, "Artist", "JAYZ", "JAY-Z", "artist-merge", stamp),
            Change(1, "AlbumArtist", "JAYZ", "JAY-Z", "artist-merge", stamp),
            Change(2, "Artist", "Jaÿ-z", "JAY-Z", "artist-merge", stamp));
        db.ArtistAliases.Add(new ArtistAlias
        {
            OwnerUserId = Owner,
            AliasKey = "jayz",
            CanonicalName = "JAY-Z",
            CreatedAtUtc = stamp,
        });
        await db.SaveChangesAsync();

        var result = await Service(db).RevertAsync(Owner, "artist-merge", stamp.Ticks);

        Assert.Equal(2, result.SongsReverted);
        Assert.Equal(3, result.ChangesReverted);
        Assert.Equal(1, result.SongsRequeued);
        Assert.Equal(1, result.AliasesRemoved);

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.Equal("JAYZ", songs[0].Artist);
        Assert.Equal("JAYZ", songs[0].AlbumArtist);
        Assert.Equal("Jaÿ-z", songs[1].Artist);
        Assert.NotEqual(LibraryBuildStatus.Done, songs[0].LibraryBuildStatus);
        Assert.NotNull(songs[0].PreviousDestinationPath);
        Assert.Empty(await db.ArtistAliases.ToListAsync());
        Assert.All(await db.SongMetadataChanges.ToListAsync(), c => Assert.NotNull(c.RevertedAtUtc));
    }

    [Fact]
    public async Task Revert_SecondCall_RevertsNothing()
    {
        await using var db = NewContext();
        var stamp = new DateTime(2026, 8, 2, 12, 0, 0, DateTimeKind.Utc);
        var song = Song(1, "/a/1.mp3");
        song.Album = "The Blueprint 3";
        db.Songs.Add(song);
        db.SongMetadataChanges.Add(Change(1, "Album", "Blueprint 3", "The Blueprint 3", "album-merge", stamp));
        await db.SaveChangesAsync();

        var first = await Service(db).RevertAsync(Owner, "album-merge", stamp.Ticks);
        Assert.Equal(1, first.ChangesReverted);
        Assert.Equal("Blueprint 3", (await db.Songs.SingleAsync()).Album);

        var second = await Service(db).RevertAsync(Owner, "album-merge", stamp.Ticks);
        Assert.Equal(0, second.ChangesReverted);
    }

    [Fact]
    public async Task Revert_HealBatch_IsRefused()
    {
        await using var db = NewContext();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Service(db).RevertAsync(Owner, "album-identity-heal", DateTime.UtcNow.Ticks));
    }

    [Fact]
    public async Task Revert_MultipleChangesOnOneField_RestoresOldestValue()
    {
        // Same field written twice within one batch (defensive — merges write once, but restore
        // order must still land on the value that predates the batch).
        await using var db = NewContext();
        var stamp = new DateTime(2026, 8, 2, 12, 0, 0, DateTimeKind.Utc);
        var song = Song(1, "/a/1.mp3");
        song.Artists = "JAY-Z";
        db.Songs.Add(song);
        db.SongMetadataChanges.AddRange(
            Change(1, "Artists", "JAYZ; Kanye West", "JAY-Z; Kanye West", "artist-merge", stamp),
            Change(1, "Artists", "JAY-Z; Kanye West", "JAY-Z", "artist-merge", stamp));
        await db.SaveChangesAsync();

        await Service(db).RevertAsync(Owner, "artist-merge", stamp.Ticks);

        Assert.Equal("JAYZ; Kanye West", (await db.Songs.SingleAsync()).Artists);
    }

    private static DedupActionHistoryService Service(MusicHoarderDbContext db) => new(
        db,
        NullLogger<DedupActionHistoryService>.Instance);

    [Fact]
    public async Task List_WithASpan_ListsOnlyTheActionsInsideIt() =>
        await AssertSpanScenario(NewContext());

    [PostgresFact]
    public async Task List_WithASpan_ListsOnlyTheActionsInsideIt_OnPostgres()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await AssertSpanScenario(database.NewContextFor(TestCurrentUserAccessor.OwnerUser));
    }

    private static async Task AssertSpanScenario(MusicHoarderDbContext db)
    {
        await using var _ = db;
        var song = Song(1, "/a/1.mp3");
        db.Songs.Add(song);
        await db.SaveChangesAsync();
        DateTime Aug(int day) => new(2026, 8, day, 12, 0, 0, DateTimeKind.Utc);
        db.SongMetadataChanges.AddRange(
            Change(song.Id, "Artist", "JAYZ", "JAY-Z", "artist-merge", Aug(5)),
            Change(song.Id, "Album", "Blueprint 3", "The Blueprint 3", "album-merge", Aug(12)),
            Change(song.Id, "Artist", "A & B", "A", "artist-credit-split", Aug(25)));
        foreach (var day in new[] { 11, 12, 13, 14, 15, 21, 22, 23, 24, 25 })
            db.SongMetadataChanges.Add(
                Change(song.Id, "AlbumArtist", "x", "Kanye West", "album-identity-heal", Aug(day).AddMinutes(1)));
        await db.SaveChangesAsync();

        var inSpan = await Service(db).ListAsync(take: 20, Aug(10), Aug(20));
        Assert.Equal(
            [("album-identity-heal", 15), ("album-identity-heal", 14), ("album-identity-heal", 13), ("album-merge", 12)],
            inSpan.Select(a => (a.Source, a.CreatedAtUtc.Day)));

        var newest = await Service(db).ListAsync(take: 20);
        Assert.Equal(
            [("album-identity-heal", 25), ("artist-credit-split", 25), ("album-identity-heal", 24),
                ("album-identity-heal", 23), ("album-merge", 12), ("artist-merge", 5)],
            newest.Select(a => (a.Source, a.CreatedAtUtc.Day)));
    }

    private static MusicHoarderDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new MusicHoarderDbContext(options);
    }

    private static SongMetadataChange Change(
        int songId, string field, string? oldValue, string? newValue, string source, DateTime stamp) => new()
        {
            SongId = songId,
            FieldName = field,
            OldValue = oldValue,
            NewValue = newValue,
            Source = source,
            Confidence = 1.0,
            CreatedAtUtc = stamp,
            AppliedAtUtc = stamp,
        };

    private static SongMetadata Song(int id, string sourcePath) => new()
    {
        OwnerUserId = Owner,
        SourcePath = sourcePath,
        FileName = Path.GetFileName(sourcePath),
        Extension = Path.GetExtension(sourcePath),
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Artist = "Test",
        Title = Path.GetFileNameWithoutExtension(sourcePath),
    };
}
