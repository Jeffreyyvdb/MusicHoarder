using System.Net;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Tests.Spotify;

public class SpotifyCatalogSearchServiceTests
{
    [Fact]
    public async Task SearchTracksAsync_SecondCallSameQuery_UsesSearchCache_SkipsHttp()
    {
        var handler = new FakeHttpHandler();
        handler.EnqueueJsonResponse("""{"access_token":"tok","token_type":"Bearer","expires_in":3600}""");
        handler.EnqueueJsonResponse("""{"tracks":{"items":[{"id":"a","name":"N","duration_ms":1,"artists":[{"name":"X"}],"album":{"name":"Al","release_date":"2020"}}]}}""");

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = CreateService(handler, cache);

        _ = await service.SearchTracksAsync("cid", "sec", "same query", CancellationToken.None);
        var firstCount = handler.SendCount;

        _ = await service.SearchTracksAsync("cid", "sec", "same query", CancellationToken.None);

        Assert.Equal(firstCount, handler.SendCount);
    }

    [Fact]
    public async Task SearchTracksAsync_ServerError_ReturnsEmptyWithoutRetrying()
    {
        var handler = new ScriptedHttpHandler();
        handler.EnqueueToken();
        handler.Enqueue(HttpStatusCode.InternalServerError, "boom");

        var tracks = await CreateService(handler).SearchTracksAsync("cid", "sec", "q", CancellationToken.None);

        Assert.Empty(tracks);
        Assert.Equal(2, handler.SendCount);
    }

    [Fact]
    public async Task GetTrackAsync_NotFound_ReturnsNullWithoutRetrying()
    {
        var handler = new ScriptedHttpHandler();
        handler.EnqueueToken();
        handler.Enqueue(HttpStatusCode.NotFound, """{"error":{"status":404}}""");

        var track = await CreateService(handler).GetTrackAsync("cid", "sec", "missing", CancellationToken.None);

        Assert.Null(track);
        Assert.Equal(2, handler.SendCount);
    }

    private static SpotifyCatalogSearchService CreateService(HttpMessageHandler handler, IMemoryCache? cache = null)
    {
        cache ??= new MemoryCache(new MemoryCacheOptions());
        var httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        var opts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/s",
            DestinationDirectory = "/d",
            SpotifyApiRequestsPerSecond = 20,
            SpotifyApiSearchLimit = 10,
            SpotifyApiSearchCacheMinutes = 60
        });
        var api = new SpotifyClientCredentialsClient(httpClient, cache, opts, NullLogger<SpotifyClientCredentialsClient>.Instance, TimeProvider.System);
        return new SpotifyCatalogSearchService(api, cache, opts);
    }

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new();

        public int SendCount { get; private set; }

        public void EnqueueJsonResponse(string json)
        {
            _responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SendCount++;
            return Task.FromResult(_responses.Dequeue());
        }
    }
}
