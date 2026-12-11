using CsCheck;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

public class TranscriptionAudioBudgetPropertyTests
{
    private static readonly Gen<(TranscriptionPurpose Purpose, int Seconds)> Request = Gen.Select(
        Gen.OneOf(TranscriptionPurpose.TimingProbe, TranscriptionPurpose.AutoResync, TranscriptionPurpose.AutoSync, TranscriptionPurpose.ManualTranscribe),
        Gen.Int[10, 900]);

    [Fact]
    [Trait("Regression", "#664")]
    public void Background_spend_never_takes_the_total_past_the_ceiling_and_a_manual_run_is_never_refused()
    {
        Gen.Select(Request.Array[1, 12], Gen.Int[300, 3000], Gen.Int[300, 3000], Gen.Int[1, 14])
            .Sample((requests, perHour, perDay, perDayRequests) =>
            {
                using var db = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
                var budget = TestBudget.Over(db, new LyricsTimingOptions
                {
                    AudioSecondsPerHour = perHour,
                    AudioSecondsPerDay = perDay,
                    RequestsPerDay = perDayRequests,
                    ProbeAudioSecondsPerDay = perDay,
                });
                var ceiling = Math.Min(perHour, perDay);
                var total = 0.0;
                var count = 0;

                foreach (var (purpose, seconds) in requests)
                {
                    var background = TranscriptionAudioBudget.IsBackground(purpose);
                    try
                    {
                        budget.SpendAsync(purpose, seconds, _ => Task.FromResult(true), default).GetAwaiter().GetResult();
                        total += seconds;
                        count++;
                        Assert.True(!background || total <= ceiling, $"background spend reached {total} of {ceiling}");
                        Assert.True(!background || count <= perDayRequests, $"background requests reached {count} of {perDayRequests}");
                    }
                    catch (TranscriptionRateLimitedException)
                    {
                        Assert.True(background, "a manual run was refused by the meter");
                        Assert.True(
                            total + seconds > ceiling || count + 1 > perDayRequests,
                            $"refused {seconds} s with {total} of {ceiling} s and {count} of {perDayRequests} requests spent");
                    }
                }
            });
    }
}
