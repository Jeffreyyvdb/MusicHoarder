using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Deezer;

internal static class DeezerTestKit
{
    /// <summary>The real catalog service over <paramref name="handler"/>; a rate limit that names no delay is retried at once.</summary>
    public static DeezerCatalogService CreateService(HttpMessageHandler handler) => new(
        new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) },
        new MemoryCache(new MemoryCacheOptions()),
        Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/s",
            DestinationDirectory = "/d",
            DeezerApiRequestsPerSecond = 20,
        }),
        NullLogger<DeezerCatalogService>.Instance)
    {
        RateLimitDefaultDelay = TimeSpan.Zero,
    };
}
