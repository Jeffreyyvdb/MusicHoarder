using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Persistence;

public class SongMetadataLightQueryTests
{
    private static MusicHoarderDbContext NewContext() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    // The include list is the opposite promise: a column that is not named is not read, however
    // many the entity has grown since. Checked over every mapped column rather than a sample.
    [Fact]
    public async Task WithOnly_ReadsTheNamedColumns_AndLeavesEveryOtherAsABlankSongHasIt()
    {
        await using var db = NewContext();
        var stored = new SongMetadata
        {
            SourcePath = "/a.flac", FileName = "a.flac", Extension = ".flac", FileSizeBytes = 42,
            LastModifiedUtc = DateTime.UtcNow, IndexedAtUtc = DateTime.UtcNow,
        }.FillExcept(db, seed: 1);
        db.Songs.Add(stored);
        await db.SaveChangesAsync();
        var columns = new SongColumnSet(
            nameof(SongMetadata.Id), nameof(SongMetadata.OwnerUserId), nameof(SongMetadata.Album),
            nameof(SongMetadata.Year), nameof(SongMetadata.IsCompilation), nameof(SongMetadata.AcquisitionIntent));

        var read = await db.Songs.WithOnly(db, columns).SingleAsync();

        var blank = SongColumnFill.Blank();
        Assert.All(SongColumnFill.Mapped(db), column =>
        {
            var expected = columns.Names.Contains(column.Name) ? stored : blank;
            Assert.Equal(column.GetValue(expected), column.GetValue(read));
            // Otherwise "left blank" proves nothing about this column.
            Assert.NotEqual(column.GetValue(blank), column.GetValue(stored));
        });
        Assert.Equal(EntityState.Detached, db.Entry(read).State);
    }

    [Fact]
    public void SongColumnSet_RefusesANameThatIsNotAColumn()
    {
        using var db = NewContext();

        Assert.Throws<ArgumentException>(() => new SongColumnSet("Albun"));
        // Computed from other columns: there is nothing to select.
        Assert.Throws<ArgumentException>(() => new SongColumnSet(nameof(SongMetadata.TrackLabel)));
        // Settable, but a navigation — selecting it would load the row it points at.
        var navigation = new SongColumnSet(nameof(SongMetadata.DuplicateOf));
        Assert.Throws<InvalidOperationException>(() => db.Songs.WithOnly(db, navigation));
    }
}
