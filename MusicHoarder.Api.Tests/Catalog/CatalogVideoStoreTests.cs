using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Catalog;

namespace MusicHoarder.Api.Tests.Catalog;

public class CatalogVideoStoreTests
{
    [Fact]
    public async Task KeepsTheLastVideoChosenPerTrack()
    {
        await using var db = NewContext();
        var store = new CatalogVideoStore(new FixedScopeFactory(db), TimeProvider.System, NullLogger<CatalogVideoStore>.Instance);

        await store.SaveAsync("42", new CatalogVideo("first", new string('x', 600), 1000), default);
        await store.SaveAsync("42", new CatalogVideo("second", "Title", null), default);

        Assert.Equal(new CatalogVideo("second", "Title", null), await store.FindAsync("42", default));
        Assert.Null(await store.FindAsync("43", default));
    }

    [Fact]
    public async Task ADatabaseThatFails_CostsOnlyTheMemory()
    {
        var db = NewContext();
        await db.DisposeAsync();
        var store = new CatalogVideoStore(new FixedScopeFactory(db), TimeProvider.System, NullLogger<CatalogVideoStore>.Instance);

        await store.SaveAsync("42", new CatalogVideo("v", "t", null), default);
        Assert.Null(await store.FindAsync("42", default));
    }
}
