using System.Net;
using System.Net.Http.Headers;
using CsCheck;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Deezer;

public class DeezerCatalogServicePropertyTests
{
    [Fact]
    [Trait("Regression", "01a37595")]
    public void A_retry_after_past_the_inline_cap_in_either_form_is_thrown_at_once_after_one_request()
    {
        Gen.Select(Gen.Int[32, 86_400], Gen.Bool, Gen.String[Gen.Char['a', 'z'], 1, 10])
            .Sample((seconds, asDate, query) =>
            {
                var handler = new CountingHandler(() =>
                {
                    var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    response.Headers.RetryAfter = asDate
                        ? new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(seconds))
                        : new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
                    return response;
                });
                var service = new DeezerCatalogService(
                    new HttpClient(handler),
                    new MemoryCache(new MemoryCacheOptions()),
                    Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
                    {
                        SourceDirectory = "/s",
                        DestinationDirectory = "/d",
                        DeezerApiRequestsPerSecond = 20,
                    }),
                    NullLogger<DeezerCatalogService>.Instance);
                using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(5));

                var thrown = Assert.ThrowsAsync<ProviderRateLimitedException>(() => service.SearchTracksAsync(query, patience.Token))
                    .GetAwaiter().GetResult();

                Assert.True(thrown.RetryAfter > TimeSpan.FromSeconds(30));
                Assert.Equal(1, handler.SendCount);
            }, threads: 1, iter: 30);
    }

    private sealed class CountingHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int SendCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SendCount++;
            return Task.FromResult(respond());
        }
    }
}
