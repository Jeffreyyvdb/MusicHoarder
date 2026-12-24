using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.AppleMusic;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;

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
        var handler = new FakeHttpHandler();
        handler.AlwaysRespond(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });

        var album = await CreateService(handler).GetAlbumAsync("42", CancellationToken.None);

        Assert.NotNull(album);
        Assert.Equal(["Artist A", null], album!.Tracks.Select(t => t.Artist));
        Assert.Equal(2020, album.Year);
    }

    private static AppleMusicCatalogService CreateService(FakeHttpHandler handler)
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        var httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        var opts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/s",
            DestinationDirectory = "/d",
            AppleMusicApiRequestsPerMinute = 60,
            AppleMusicApiSearchLimit = 10,
            AppleMusicApiSearchCacheMinutes = 60,
        });
        return new AppleMusicCatalogService(httpClient, cache, opts, NullLogger<AppleMusicCatalogService>.Instance);
    }

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private Func<HttpResponseMessage>? _factory;

        public int SendCount { get; private set; }

        public void AlwaysRespond(Func<HttpResponseMessage> factory) => _factory = factory;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SendCount++;
            return Task.FromResult(_factory!());
        }
    }
}
