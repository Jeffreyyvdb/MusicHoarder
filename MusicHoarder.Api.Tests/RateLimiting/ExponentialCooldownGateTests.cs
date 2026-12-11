using MusicHoarder.Api.RateLimiting;

namespace MusicHoarder.Api.Tests.RateLimiting;

public class ExponentialCooldownGateTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SingleBucket_KeepCounter_DoublesOnSingleProbeUpToMax_AndResetsOnAnswer()
    {
        var gate = new ExponentialCooldownGate(
            failuresToTrip: 5,
            firstCooldown: TimeSpan.FromHours(1),
            maxCooldown: TimeSpan.FromHours(24),
            resetCounterOnTrip: false);
        var now = Start;

        for (var i = 0; i < 4; i++)
            Assert.Null(gate.Failed(now));

        var first = gate.Failed(now);
        Assert.Equal(new CooldownTrip(5, now + TimeSpan.FromHours(1)), first);
        Assert.True(gate.IsClosed(now + TimeSpan.FromMinutes(59)));

        // Single failed probe after expiry doubles the cooldown up to 24h: 2h, 4h, 8h, 16h, 24h, 24h.
        var expectedHours = new[] { 2, 4, 8, 16, 24, 24 };
        var expectedFailures = 6;
        foreach (var hours in expectedHours)
        {
            now += TimeSpan.FromHours(25);
            Assert.False(gate.IsClosed(now));
            var trip = gate.Failed(now);
            Assert.Equal(new CooldownTrip(expectedFailures++, now + TimeSpan.FromHours(hours)), trip);
        }

        // Answer resets both the consecutive failure counter and the cooldown back to 1h.
        now += TimeSpan.FromHours(25);
        gate.Answered();
        for (var i = 0; i < 4; i++)
            Assert.Null(gate.Failed(now));
        Assert.Equal(new CooldownTrip(5, now + TimeSpan.FromHours(1)), gate.Failed(now));
    }

    [Fact]
    public void SingleBucket_ResetCounterOnTrip_RequiresFullRunAfterExpiry_AndIgnoresInFlightFailures()
    {
        var gate = new ExponentialCooldownGate(
            failuresToTrip: 3,
            firstCooldown: TimeSpan.FromMinutes(10),
            maxCooldown: TimeSpan.FromMinutes(35),
            resetCounterOnTrip: true);
        var now = Start;

        Assert.Null(gate.Failed(now));
        Assert.Null(gate.Failed(now));
        Assert.Equal(new CooldownTrip(3, now + TimeSpan.FromMinutes(10)), gate.Failed(now));

        // Late in-flight failures while closed do not advance the counter.
        for (var i = 0; i < 5; i++)
            Assert.Null(gate.Failed(now + TimeSpan.FromSeconds(5)));

        now += TimeSpan.FromMinutes(10);
        Assert.False(gate.IsClosed(now));
        Assert.Null(gate.Failed(now));
        Assert.Null(gate.Failed(now));
        Assert.Equal(new CooldownTrip(3, now + TimeSpan.FromMinutes(20)), gate.Failed(now));

        // Next doubling caps at 35m (20m * 2 > 35m).
        now += TimeSpan.FromMinutes(20);
        Assert.Null(gate.Failed(now));
        Assert.Null(gate.Failed(now));
        Assert.Equal(new CooldownTrip(3, now + TimeSpan.FromMinutes(35)), gate.Failed(now));
    }

    [Fact]
    public void Keyed_TracksCountsPerKey_AndOnlyResetsLastCooldownWhenAllKeysClear()
    {
        var gate = new ExponentialCooldownGate<string>(
            failuresToTrip: 2,
            firstCooldown: TimeSpan.FromMinutes(10),
            maxCooldown: TimeSpan.FromHours(1),
            resetCounterOnTrip: false);
        var now = Start;

        // Key "a" trips the gate (10m).
        Assert.Null(gate.Failed("a", now));
        Assert.Equal(new CooldownTrip(2, now + TimeSpan.FromMinutes(10)), gate.Failed("a", now));

        // Answering an unrelated key "b" while "a" still has failures must not reset _lastCooldown.
        now += TimeSpan.FromMinutes(10);
        gate.Answered("b");
        Assert.Equal(new CooldownTrip(3, now + TimeSpan.FromMinutes(20)), gate.Failed("a", now));

        // Answering "a" clears the last failing key, so _lastCooldown resets back to 10m.
        now += TimeSpan.FromMinutes(20);
        gate.Answered("a");
        Assert.Null(gate.Failed("a", now));
        Assert.Equal(new CooldownTrip(2, now + TimeSpan.FromMinutes(10)), gate.Failed("a", now));
    }

    [Fact]
    public void RetryAfter_BeforeThreshold_ClosesGateWithoutTrippingOrDoubling()
    {
        var gate = new ExponentialCooldownGate(
            failuresToTrip: 5,
            firstCooldown: TimeSpan.FromHours(1),
            maxCooldown: TimeSpan.FromHours(24),
            resetCounterOnTrip: false);
        var now = Start;

        Assert.Null(gate.Failed(now, TimeSpan.FromMinutes(15)));
        Assert.True(gate.IsClosed(now + TimeSpan.FromMinutes(14)));
        Assert.False(gate.IsClosed(now + TimeSpan.FromMinutes(15)));

        // Four more failures after the Retry-After pause ends trip at the first cooldown (1h), not 2h.
        now += TimeSpan.FromMinutes(15);
        for (var i = 0; i < 3; i++)
            Assert.Null(gate.Failed(now));
        Assert.Equal(new CooldownTrip(5, now + TimeSpan.FromHours(1)), gate.Failed(now));
    }

    [Fact]
    public void RetryAfter_WhileAlreadyClosed_ExtendsOnlyWhenLongerThanCurrentClose()
    {
        var gate = new ExponentialCooldownGate(
            failuresToTrip: 2,
            firstCooldown: TimeSpan.FromHours(1),
            maxCooldown: TimeSpan.FromHours(24),
            resetCounterOnTrip: true);
        var now = Start;

        Assert.Null(gate.Failed(now));
        Assert.Equal(new CooldownTrip(2, now + TimeSpan.FromHours(1)), gate.Failed(now));

        // Shorter Retry-After does not shrink the existing cooldown.
        Assert.Null(gate.Failed(now + TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)));
        Assert.True(gate.IsClosed(now + TimeSpan.FromMinutes(59)));

        // Longer Retry-After extends _closedUntil.
        var lateTime = now + TimeSpan.FromMinutes(10);
        Assert.Null(gate.Failed(lateTime, TimeSpan.FromHours(3)));
        Assert.True(gate.IsClosed(lateTime + TimeSpan.FromHours(3) - TimeSpan.FromSeconds(1)));
        Assert.False(gate.IsClosed(lateTime + TimeSpan.FromHours(3)));
    }

    [Fact]
    public void RetryAfter_OnTrip_ActsAsFloorWithoutInflatingLastCooldown()
    {
        var gate = new ExponentialCooldownGate(
            failuresToTrip: 2,
            firstCooldown: TimeSpan.FromHours(1),
            maxCooldown: TimeSpan.FromHours(24),
            resetCounterOnTrip: false);
        var now = Start;

        Assert.Null(gate.Failed(now));
        // Retry-After (3h) > firstCooldown (1h), so gate closes for 3h, while _lastCooldown remains 1h.
        Assert.Equal(new CooldownTrip(2, now + TimeSpan.FromHours(3)), gate.Failed(now, TimeSpan.FromHours(3)));

        // Next failed probe doubles _lastCooldown from 1h to 2h (not 6h).
        now += TimeSpan.FromHours(3);
        Assert.Equal(new CooldownTrip(3, now + TimeSpan.FromHours(2)), gate.Failed(now));
    }

    [Fact]
    public void RetryAfter_NegativeAndExcessiveValues_AreClampedToZeroAndMaxCooldown()
    {
        var gate = new ExponentialCooldownGate(
            failuresToTrip: 5,
            firstCooldown: TimeSpan.FromHours(1),
            maxCooldown: TimeSpan.FromHours(24),
            resetCounterOnTrip: false);

        // Negative Retry-After is clamped to zero and does not close the gate.
        Assert.Null(gate.Failed(Start, TimeSpan.FromMinutes(-5)));
        Assert.False(gate.IsClosed(Start));

        // Excessive Retry-After is clamped to maxCooldown (24h).
        Assert.Null(gate.Failed(Start, TimeSpan.FromDays(30)));
        Assert.True(gate.IsClosed(Start + TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1)));
        Assert.False(gate.IsClosed(Start + TimeSpan.FromHours(24)));
    }

    [Fact]
    public void Constructor_RejectsInvalidArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ExponentialCooldownGate(0, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ExponentialCooldownGate(1, TimeSpan.Zero, TimeSpan.FromHours(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ExponentialCooldownGate(1, TimeSpan.FromMinutes(-1), TimeSpan.FromHours(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ExponentialCooldownGate(1, TimeSpan.FromHours(2), TimeSpan.FromHours(1)));
    }

    [Fact]
    public async Task ConcurrentCalls_AreThreadSafeAndTripExactlyOncePerWindow()
    {
        var gate = new ExponentialCooldownGate(
            failuresToTrip: 5,
            firstCooldown: TimeSpan.FromMinutes(10),
            maxCooldown: TimeSpan.FromHours(1),
            resetCounterOnTrip: true);

        var trips = await Task.WhenAll(
            Enumerable.Range(0, 32).Select(_ => Task.Run(() => gate.Failed(Start))));

        var tripCount = trips.Count(t => t is not null);
        Assert.Equal(1, tripCount);
        Assert.True(gate.IsClosed(Start + TimeSpan.FromMinutes(9)));
    }
}
