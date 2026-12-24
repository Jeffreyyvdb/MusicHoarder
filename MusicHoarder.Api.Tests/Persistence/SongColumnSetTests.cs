using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Persistence;

/// <summary>
/// One list of columns is the projection, the in-memory copy and what a stamp covers. A result
/// remembered under such a stamp is only safe if the three really are the same list — checked
/// here over every column the model maps, so a column added later is covered without anyone
/// remembering this file.
/// </summary>
public class SongColumnSetTests
{
    private static MusicHoarderDbContext NewContext() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    // Column by column: a copy carries a column exactly when the set names it.
    [Fact]
    public void ACopyCarries_ExactlyTheColumnsTheSetNames()
    {
        using var db = NewContext();
        var filled = SongColumnFill.Blank().FillExcept(db, seed: 5);
        filled.Id = 42;
        var mapped = SongColumnFill.Mapped(db);

        Assert.All(mapped, column =>
        {
            var changed = SongColumnFill.Blank();
            column.SetValue(changed, column.GetValue(filled));
            var naming = new SongColumnSet(column.Name);
            var other = new SongColumnSet(mapped.First(c => c.Name != column.Name).Name);

            Assert.Equal(column.GetValue(filled), column.GetValue(naming.Copy(changed)));
            Assert.Equal(column.GetValue(SongColumnFill.Blank()), column.GetValue(other.Copy(changed)));
        });
    }

    [Fact]
    public void Union_And_With_NameEveryColumnOnce()
    {
        var names = new SongColumnSet(nameof(SongMetadata.Artist), nameof(SongMetadata.Album));
        var ids = new SongColumnSet(nameof(SongMetadata.Id), nameof(SongMetadata.Album));

        Assert.Equal(["Album", "Artist", "Id"], SongColumnSet.Union(names, ids).Names.Order());
        Assert.Equal(["Album", "Artist", "Year"], names.With(nameof(SongMetadata.Year), nameof(SongMetadata.Album)).Names.Order());
        Assert.Equal(["Album", "Artist"], names.Names.Order());
    }
}
