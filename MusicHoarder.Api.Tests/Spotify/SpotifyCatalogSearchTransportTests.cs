using System.Net;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Tests.Spotify;

/// <summary>
/// Pins the app-token transport behind the catalog lookups, observed through the public
/// service surface: how a client-credentials token is requested and cached, and what a 429,
/// a 401 and a plain failure from the Web API do to the call. Both the track-search path
/// and the generic lookup path (via <c>GetTrackAsync</c>) are exercised so that the two
/// have to agree.
/// </summary>
public class SpotifyCatalogSearchTransportTests
{
    // ── other failures ──────────────────────────────────────────────────────────────────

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

    // ── helpers ─────────────────────────────────────────────────────────────────────────

    private static SpotifyCatalogSearchService CreateService(ScriptedHttpHandler handler, IMemoryCache? cache = null)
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
}
