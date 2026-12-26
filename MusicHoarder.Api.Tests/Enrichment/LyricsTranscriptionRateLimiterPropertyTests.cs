using CsCheck;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Enrichment;

public class LyricsTranscriptionRateLimiterPropertyTests
{
    [Fact]
    [Trait("Regression", "#461")]
    public Task Callers_racing_for_slots_are_admitted_up_to_the_per_minute_allowance_and_no_further() =>
        Gen.Select(Gen.Int[1, 25], Gen.Int[0, 60]).SampleAsync(async (allowance, callers) =>
        {
            var limiter = new LyricsTranscriptionRateLimiter(
                new MutableOptionsMonitor<LyricsTranscriptionOptions>(new LyricsTranscriptionOptions { RequestsPerMinute = allowance }),
                NullLogger<LyricsTranscriptionRateLimiter>.Instance);

            var admitted = await Task.WhenAll(Enumerable.Range(0, callers)
                .Select(_ => Task.Run(() => limiter.TryAcquireAsync(TimeSpan.Zero, CancellationToken.None))));

            Assert.Equal(Math.Min(allowance, callers), admitted.Count(a => a));
        });
}
