using System.Net;
using System.Net.Http.Headers;
using CsCheck;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.AppleMusic;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.AppleMusic;

[Collection(ITunesThrottleCollection.Name)]
public sealed class AppleMusicCatalogServicePropertyTests : IDisposable
{
    private static readonly Gen<HttpStatusCode> Throttled = Gen.OneOf(HttpStatusCode.TooManyRequests, HttpStatusCode.Forbidden);

    private static readonly Gen<string> Query =
        Gen.Select(Gen.String[Gen.Char['a', 'z'], 1, 10], Gen.String[Gen.Char['a', 'z'], 1, 10], (a, b) => $"{a} {b}");

    public void Dispose() => ITunesThrottle.ResetBackoffForTests();

    [Fact]
    [Trait("Regression", "#88")]
    public void A_search_iTunes_keeps_throttling_asks_it_at_most_twice()
    {
        Gen.Select(Throttled.Array[2, 2], Query)
            .Sample((statuses, query) =>
            {
                ITunesThrottle.ResetBackoffForTests();
                var next = 0;
                var handler = new CountingHandler(() => Throttle(statuses[next++ % statuses.Length], TimeSpan.FromMilliseconds(1)));

                Assert.ThrowsAsync<ProviderRateLimitedException>(() => Service(handler).SearchTracksAsync(query))
                    .GetAwaiter().GetResult();

                Assert.Equal(2, handler.SendCount);
            }, threads: 1, iter: 30);
    }

    [Fact]
    [Trait("Regression", "#88")]
    public void Once_iTunes_throttles_one_search_no_other_search_reaches_it_inside_the_window()
    {
        Gen.Select(Throttled, Gen.Int[31, 7200], Query, Query.Array[1, 4])
            .Sample((status, retryAfterSeconds, first, others) =>
            {
                ITunesThrottle.ResetBackoffForTests();
                var handler = new CountingHandler(() => Throttle(status, TimeSpan.FromSeconds(retryAfterSeconds)));
                var service = Service(handler);

                Assert.ThrowsAsync<ProviderRateLimitedException>(() => service.SearchTracksAsync(first))
                    .GetAwaiter().GetResult();
                foreach (var other in others.Where(o => o != first))
                {
                    Assert.ThrowsAsync<ProviderRateLimitedException>(() => service.SearchTracksAsync(other))
                        .GetAwaiter().GetResult();
                }

                Assert.Equal(1, handler.SendCount);
            }, threads: 1, iter: 30);
    }

    [Fact]
    [Trait("Regression", "01a37595")]
    public void A_retry_after_past_the_inline_cap_in_either_form_is_thrown_at_once_after_one_request()
    {
        Gen.Select(Throttled, Gen.Int[32, 86_400], Gen.Bool, Query)
            .Sample((status, seconds, asDate, query) =>
            {
                ITunesThrottle.ResetBackoffForTests();
                var handler = new CountingHandler(() =>
                {
                    var response = new HttpResponseMessage(status);
                    response.Headers.RetryAfter = asDate
                        ? new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(seconds))
                        : new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
                    return response;
                });
                using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(5));

                var thrown = Assert.ThrowsAsync<ProviderRateLimitedException>(() => Service(handler).SearchTracksAsync(query, patience.Token))
                    .GetAwaiter().GetResult();

                Assert.True(thrown.RetryAfter > TimeSpan.FromSeconds(30));
                Assert.Equal(1, handler.SendCount);
            }, threads: 1, iter: 30);
    }

    private static HttpResponseMessage Throttle(HttpStatusCode status, TimeSpan retryAfter)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter);
        return response;
    }

    private static AppleMusicCatalogService Service(CountingHandler handler) =>
        new(
            new HttpClient(handler),
            new MemoryCache(new MemoryCacheOptions()),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "/s",
                DestinationDirectory = "/d",
                AppleMusicApiRequestsPerMinute = 60,
                AppleMusicApiSearchLimit = 10,
                AppleMusicApiSearchCacheMinutes = 60,
            }),
            NullLogger<AppleMusicCatalogService>.Instance);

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
