using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Enrichment;

/// <summary>
/// Local admission control for the transcription endpoint.
///
/// This exists because of a real production failure: the probe budget metered audio-seconds only, so a
/// sweep of thirty-second windows sailed past an hourly audio budget while running head-first into the
/// provider's 20-requests-per-minute ceiling. Both meters have to be honoured, and the request one has to
/// sit below the retry loop, because a retry is another request against the provider's count.
/// </summary>
public class LyricsTranscriptionRateLimiterTests
{
    private static LyricsTranscriptionRateLimiter New(LyricsTranscriptionOptions opts) =>
        new(new MutableOptionsMonitor<LyricsTranscriptionOptions>(opts),
            NullLogger<LyricsTranscriptionRateLimiter>.Instance);

    [Fact]
    public async Task waits_for_a_slot_when_it_is_allowed_to()
    {
        // With room to wait, the answer is "shortly" rather than "no" — a background sweep would rather
        // pause a moment than come back through the whole database again.
        var limiter = New(new LyricsTranscriptionOptions { RequestsPerMinute = 1 });
        Assert.True(await limiter.TryAcquireAsync(TimeSpan.Zero, CancellationToken.None));

        // The slot is a minute away, so even a generous-but-shorter wait must decline rather than block.
        var start = DateTime.UtcNow;
        Assert.False(await limiter.TryAcquireAsync(TimeSpan.FromMilliseconds(200), CancellationToken.None));
        Assert.True(DateTime.UtcNow - start < TimeSpan.FromSeconds(5), "declining must be prompt, not a stall");
    }

    [Fact]
    public async Task a_provider_backoff_pauses_callers_that_still_have_slots()
    {
        // A 429 is a statement about the whole organisation's quota, so one worker learning about it has to
        // slow every worker down — not just itself, or the others walk straight into the same wall.
        var limiter = New(new LyricsTranscriptionOptions { RequestsPerMinute = 50 });

        limiter.NoteBackoff(TimeSpan.FromMinutes(2));

        Assert.False(await limiter.TryAcquireAsync(TimeSpan.Zero, CancellationToken.None));
    }

    [Fact]
    public void a_long_backoff_still_reports_the_providers_real_wait_to_whoever_asks()
    {
        // A spent daily quota answers in hours. The pause stays capped, but a person told "try again in about
        // 5 minutes" would come back to the same refusal, so the uncapped answer is what gets reported.
        var limiter = New(new LyricsTranscriptionOptions { RequestsPerMinute = 50 });

        limiter.NoteBackoff(TimeSpan.FromHours(3));

        Assert.True(limiter.BackoffRemaining <= TimeSpan.FromMinutes(5));
        Assert.InRange(limiter.RetryRemaining.TotalHours, 2.99, 3.0);
    }

    [Fact]
    public void a_longer_backoff_extends_the_pause_and_a_shorter_one_does_not_shorten_it()
    {
        // Two workers can discover the limit at once; the pause must settle on the later instant, or the
        // second (shorter) report would release everyone early and start the storm again.
        var limiter = New(new LyricsTranscriptionOptions { RequestsPerMinute = 50 });

        limiter.NoteBackoff(TimeSpan.FromMinutes(3));
        limiter.NoteBackoff(TimeSpan.FromSeconds(5));

        Assert.True(limiter.BackoffRemaining > TimeSpan.FromMinutes(2));
    }
}
