using MusicHoarder.Api.AppleMusic;

namespace MusicHoarder.Api.Tests.AppleMusic;

/// <summary>
/// Tests that share iTunes's process-wide pace and backoff window run one at a time, at a pace that
/// does not make each test wait two seconds for a permit.
/// </summary>
[CollectionDefinition(Name)]
public sealed class ITunesThrottleCollection : ICollectionFixture<ITunesThrottleCollection.FastPace>
{
    public const string Name = "iTunes throttle";

    public sealed class FastPace : IDisposable
    {
        public FastPace() => ITunesThrottle.PaceForTests = TimeSpan.FromMilliseconds(1);

        public void Dispose() => ITunesThrottle.PaceForTests = null;
    }
}

[Collection(ITunesThrottleCollection.Name)]
public class AppleMusicCatalogServiceTests
{
    public AppleMusicCatalogServiceTests() => AppleMusicCatalogService.ResetBackoffForTests();

    [Fact]
    public async Task GetAlbumAsync_KeepsEachTracksOwnArtist()
    {
        // A compilation's tracks are credited to their own artists, not the album's.
        const string json = """
            {"resultCount":3,"results":[
              {"wrapperType":"collection","collectionId":42,"collectionName":"Hits","artistName":"Various Artists","releaseDate":"2020-01-01T08:00:00Z"},
              {"wrapperType":"track","trackId":1,"trackName":"One","artistName":"Artist A","discNumber":1,"trackNumber":1,"trackTimeMillis":200000},
              {"wrapperType":"track","trackId":2,"trackName":"Two","discNumber":1,"trackNumber":2,"trackTimeMillis":180000}
            ]}
            """;
        var handler = new FakeHandler(_ => FakeHandler.Json(json));

        var album = await AppleMusicCatalogServicePropertyTests.Service(handler).GetAlbumAsync("42", CancellationToken.None);

        Assert.NotNull(album);
        Assert.Equal(["Artist A", null], album!.Tracks.Select(t => t.Artist));
        Assert.Equal(2020, album.Year);
    }
}
