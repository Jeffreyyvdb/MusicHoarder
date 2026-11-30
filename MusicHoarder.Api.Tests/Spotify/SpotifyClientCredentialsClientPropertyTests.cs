using System.Net;
using CsCheck;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Playback;

namespace MusicHoarder.Api.Tests.Spotify;

public class SpotifyClientCredentialsClientPropertyTests
{
    private const int InlineCapSeconds = 30;
    private static readonly string[] Endpoints = ["albums", "tracks", "search", "artists"];

    [Fact]
    [Trait("Regression", "3d77c260")]
    public void A_long_retry_after_is_thrown_at_once_and_closes_only_that_endpoint_until_it_expires()
    {
        Gen.Int[InlineCapSeconds + 1, 86_400]
            .SelectMany(seconds => Gen.Int[0, seconds - 1].Select(elapsed => (seconds, elapsed)))
            .Select(Gen.Int[0, Endpoints.Length - 1], Gen.Int[1, Endpoints.Length - 1],
                (wait, blocked, offset) => (wait.seconds, wait.elapsed, Blocked: Endpoints[blocked], Other: Endpoints[(blocked + offset) % Endpoints.Length]))
            .Sample(c =>
            {
                var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 13, 12, 0, 0, TimeSpan.Zero));
                var handler = new ScriptedHttpHandler();
                handler.EnqueueToken();
                handler.Enqueue(HttpStatusCode.TooManyRequests, retryAfter: TimeSpan.FromSeconds(c.seconds));
                var client = new SpotifyClientCredentialsClient(
                    new HttpClient(handler),
                    new MemoryCache(new MemoryCacheOptions()),
                    Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
                    {
                        SourceDirectory = "/s",
                        DestinationDirectory = "/d",
                        SpotifyApiRequestsPerSecond = 20,
                        SpotifyApiMaxInlineRetryAfterSeconds = InlineCapSeconds,
                    }),
                    NullLogger<SpotifyClientCredentialsClient>.Instance,
                    clock);
                using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(5));

                Assert.ThrowsAsync<ProviderRateLimitedException>(
                    () => client.GetJsonAsync("cid", "sec", Url(c.Blocked, "a"), patience.Token)).GetAwaiter().GetResult();
                Assert.Equal(2, handler.SendCount);

                clock.Advance(TimeSpan.FromSeconds(c.elapsed));
                var skipped = Assert.ThrowsAsync<ProviderRateLimitedException>(
                    () => client.GetJsonAsync("cid", "sec", Url(c.Blocked, "b"), patience.Token)).GetAwaiter().GetResult();
                Assert.Equal(TimeSpan.FromSeconds(c.seconds - c.elapsed), skipped.RetryAfter);
                Assert.Equal(2, handler.SendCount);

                handler.EnqueueJson("""{"ok":true}""");
                Assert.Equal("""{"ok":true}""", client.GetJsonAsync("cid", "sec", Url(c.Other, "c"), patience.Token).GetAwaiter().GetResult());
            }, threads: 1, iter: 50);
    }

    private static string Url(string endpoint, string id) =>
        endpoint == "search" ? $"https://api.spotify.com/v1/search?q={id}&type=track" : $"https://api.spotify.com/v1/{endpoint}/{id}";
}
