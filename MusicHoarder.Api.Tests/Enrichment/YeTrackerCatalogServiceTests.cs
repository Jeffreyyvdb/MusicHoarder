using Microsoft.Extensions.Options;
using MusicHoarder.Api.Enrichment.Providers;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Enrichment;

public class YeTrackerCatalogServiceTests
{
    private static YeTrackerCatalogService Catalog(int searchLimit, params TrackerSong[] songs) =>
        new(songs, Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/s",
            DestinationDirectory = "/d",
            TrackerSearchLimit = searchLimit,
        }));

    private static TrackerSong Song(string name, params string[] aliases) =>
        new(0, name, aliases, "unreleased", "Donda", "Kanye West", null, null, null);

    [Fact]
    public async Task SearchAsync_RespectsSearchLimit()
    {
        var catalog = Catalog(2,
            Song("Love 1"), Song("Love 2"), Song("Love 3"), Song("Love 4"), Song("Love 5"));

        var results = await catalog.SearchAsync("Love");

        Assert.Equal(2, results.Count);
    }

    [Fact]
    public async Task SearchAsync_EmptyQuery_ReturnsEmpty()
    {
        var catalog = Catalog(20, Song("Famous"));

        Assert.Empty(await catalog.SearchAsync(""));
        Assert.Empty(await catalog.SearchAsync("   "));
    }
}
