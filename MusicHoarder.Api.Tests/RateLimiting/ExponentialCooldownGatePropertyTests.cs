using CsCheck;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.RateLimiting;

namespace MusicHoarder.Api.Tests.RateLimiting;

public class ExponentialCooldownGatePropertyTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    [Trait("Regression", "#752")]
    public void Five_refused_requests_of_one_kind_close_the_gate_for_an_hour_whatever_else_is_answered_between_them()
    {
        Gen.Select(Gen.Enum<GeniusRequest>(), Gen.Int[0, 3].Array[5])
            .Sample((refused, answeredOthersBefore) =>
            {
                var gate = new ExponentialCooldownGate<GeniusRequest>(
                    failuresToTrip: 5,
                    firstCooldown: TimeSpan.FromHours(1),
                    maxCooldown: TimeSpan.FromHours(24),
                    resetCounterOnTrip: false);
                var other = refused == GeniusRequest.Search ? GeniusRequest.SongPage : GeniusRequest.Search;
                for (var i = 0; i < 5; i++)
                {
                    for (var a = 0; a < answeredOthersBefore[i]; a++)
                        gate.Answered(other);
                    Assert.False(gate.IsClosed(Now), $"closed after {i} refusals");
                    gate.Failed(refused, Now);
                }

                Assert.True(gate.IsClosed(Now.AddMinutes(59)));
                Assert.False(gate.IsClosed(Now.AddMinutes(61)));
            });
    }

    [Fact]
    [Trait("Regression", "#752")]
    public void An_answer_of_the_refused_kind_starts_its_count_over()
    {
        Gen.Select(Gen.Enum<GeniusRequest>(), Gen.Int[1, 4], Gen.Int[0, 4])
            .Sample((kind, before, after) =>
            {
                var gate = new ExponentialCooldownGate<GeniusRequest>(
                    failuresToTrip: 5,
                    firstCooldown: TimeSpan.FromHours(1),
                    maxCooldown: TimeSpan.FromHours(24),
                    resetCounterOnTrip: false);
                for (var i = 0; i < before; i++)
                    gate.Failed(kind, Now);
                gate.Answered(kind);
                for (var i = 0; i < after; i++)
                    gate.Failed(kind, Now);

                Assert.False(gate.IsClosed(Now));
            });
    }

    [Fact]
    public void Reset_on_trip_requires_a_full_threshold_after_expiry_regardless_of_in_flight_failures()
    {
        Gen.Select(Gen.Int[1, 8], Gen.Int[0, 10])
            .Sample((threshold, inFlightFailures) =>
            {
                var first = TimeSpan.FromMinutes(10);
                var max = TimeSpan.FromHours(6);
                var gate = new ExponentialCooldownGate(threshold, first, max, resetCounterOnTrip: true);

                for (var i = 0; i < threshold - 1; i++)
                    Assert.Null(gate.Failed(Now));
                var firstTrip = gate.Failed(Now);
                Assert.NotNull(firstTrip);
                Assert.Equal(Now + first, firstTrip.Value.Until);

                // In-flight failures while closed must not pre-charge the next run.
                for (var i = 0; i < inFlightFailures; i++)
                    Assert.Null(gate.Failed(Now.AddSeconds(1)));

                var afterExpiry = firstTrip.Value.Until;
                Assert.False(gate.IsClosed(afterExpiry));

                for (var i = 0; i < threshold - 1; i++)
                    Assert.Null(gate.Failed(afterExpiry));
                var secondTrip = gate.Failed(afterExpiry);
                Assert.NotNull(secondTrip);
                Assert.Equal(afterExpiry + TimeSpan.FromTicks(Math.Min(first.Ticks * 2, max.Ticks)), secondTrip.Value.Until);
            });
    }

    [Fact]
    public void Keep_counter_doubles_on_a_single_failed_probe_after_expiry()
    {
        Gen.Select(Gen.Int[1, 8], Gen.Int[0, 10])
            .Sample((threshold, inFlightFailures) =>
            {
                var first = TimeSpan.FromHours(1);
                var max = TimeSpan.FromHours(24);
                var gate = new ExponentialCooldownGate(threshold, first, max, resetCounterOnTrip: false);

                for (var i = 0; i < threshold - 1; i++)
                    Assert.Null(gate.Failed(Now));
                var firstTrip = gate.Failed(Now);
                Assert.NotNull(firstTrip);
                Assert.Equal(Now + first, firstTrip.Value.Until);

                for (var i = 0; i < inFlightFailures; i++)
                    Assert.Null(gate.Failed(Now.AddSeconds(1)));

                var afterExpiry = firstTrip.Value.Until;
                var secondTrip = gate.Failed(afterExpiry);
                Assert.NotNull(secondTrip);
                Assert.Equal(afterExpiry + TimeSpan.FromHours(2), secondTrip.Value.Until);
            });
    }

    [Fact]
    public void RetryAfter_is_always_clamped_to_zero_and_maxCooldown()
    {
        Gen.Select(Gen.Int[-3600, 200_000], Gen.Bool)
            .Sample((retryAfterSeconds, resetCounterOnTrip) =>
            {
                var max = TimeSpan.FromHours(24);
                var gate = new ExponentialCooldownGate(
                    failuresToTrip: 5,
                    firstCooldown: TimeSpan.FromHours(1),
                    maxCooldown: max,
                    resetCounterOnTrip: resetCounterOnTrip);

                var requested = TimeSpan.FromSeconds(retryAfterSeconds);
                var expected = TimeSpan.FromTicks(Math.Clamp(requested.Ticks, 0, max.Ticks));

                Assert.Null(gate.Failed(Now, requested));

                if (expected == TimeSpan.Zero)
                {
                    Assert.False(gate.IsClosed(Now));
                }
                else
                {
                    Assert.True(gate.IsClosed(Now + expected - TimeSpan.FromTicks(1)));
                    Assert.False(gate.IsClosed(Now + expected));
                }
            });
    }
}
