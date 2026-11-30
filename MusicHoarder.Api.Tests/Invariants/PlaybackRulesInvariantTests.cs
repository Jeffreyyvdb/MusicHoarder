using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Playback;
using MusicHoarder.Api.Tests.Playback;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>Invariants of the pure playback-sync rules (slice F1), checked over every input of a stated grid.</summary>
public sealed class PlaybackRulesInvariantTests
{
    private static readonly DateTime Reported = new(2026, 9, 25, 10, 0, 0, DateTimeKind.Utc);

    private static readonly long[] Positions = [-5, 0, 1, 999, 100_000, 199_999, 200_000, 229_999, 230_000, 260_000];
    private static readonly long?[] Durations = [null, 1, 1_000, 200_000];
    private static readonly double[] Rates = [0.0625, 0.5, 1.0, 1.5, 16.0];
    private static readonly TimeSpan[] Elapsed =
        [TimeSpan.Zero, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(75),
         TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(231), TimeSpan.FromHours(1)];
    private static readonly TimeSpan?[] UnreachableAfter =
        [null, TimeSpan.FromSeconds(-1), TimeSpan.Zero, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(75), TimeSpan.FromHours(1)];

    [Fact]
    public void Project_keeps_the_position_in_range_stops_when_unreachable_and_freezes_where_it_stopped()
    {
        var cases = 0;
        foreach (var position in Positions)
        foreach (var duration in Durations)
        foreach (var rate in Rates)
        foreach (var playing in new[] { false, true })
        foreach (var elapsed in Elapsed)
        foreach (var unreachableAfter in UnreachableAfter)
        {
            var now = Reported + elapsed;
            DateTime? since = unreachableAfter is { } u ? Reported + u : null;
            if (since > now) continue;
            var what = $"pos={position} dur={duration} rate={rate} playing={playing} now=+{elapsed} since={unreachableAfter}";
            var p = PlaybackRules.Project(position, Reported, duration, playing, rate, now, since);

            Assert.True(p.PositionMs >= 0 && (duration is not { } d || p.PositionMs <= d), $"{what}: position {p.PositionMs} out of [0, duration]");
            if (since is not null)
                Assert.False(p.IsPlaying, $"{what}: reported playing while its device is unreachable");
            if (!playing)
            {
                Assert.False(p.IsPlaying, $"{what}: a paused session plays");
                Assert.True(p.FrozenAtUtc is null, $"{what}: a paused session has a freeze time");
                Assert.Equal(Math.Clamp(position, 0, duration ?? long.MaxValue), p.PositionMs);
                cases++;
                continue;
            }

            if (p.IsPlaying)
            {
                Assert.True(p.FrozenAtUtc is null, $"{what}: playing but frozen");
                var later = PlaybackRules.Project(position, Reported, duration, playing, rate, now + TimeSpan.FromMilliseconds(500), since);
                Assert.True(later.PositionMs >= p.PositionMs, $"{what}: position ran backwards {p.PositionMs} -> {later.PositionMs}");
            }
            else
            {
                Assert.True(p.FrozenAtUtc is { } frozen && frozen >= Reported && frozen <= now,
                    $"{what}: freeze time {p.FrozenAtUtc} outside [report, now]");
                foreach (var further in Elapsed)
                {
                    var after = PlaybackRules.Project(position, Reported, duration, playing, rate, now + further, since);
                    Assert.True(after == p, $"{what}: frozen at {p.PositionMs}@{p.FrozenAtUtc}, {further} later {after.PositionMs}@{after.FrozenAtUtc}");
                }
                var remembered = PlaybackRules.Project(p.PositionMs, p.FrozenAtUtc!.Value, duration, false, rate, now + TimeSpan.FromHours(2), null);
                Assert.True(remembered.PositionMs == p.PositionMs, $"{what}: written back as {p.PositionMs}, read back as {remembered.PositionMs}");
            }
            cases++;
        }
        Assert.True(cases > 10_000, $"only {cases} cases");
    }

    [Fact]
    public void TrimQueue_keeps_the_current_song_and_fifty_before_it_caps_at_1000_and_is_idempotent()
    {
        var cases = 0;
        for (var length = 0; length <= 1_102; length++)
        {
            var queue = Enumerable.Range(10_000, length).ToArray();
            var indices = length is 1_001 or 1_050 or 2_000
                ? Enumerable.Range(0, length)
                : new[] { 0, 1, 49, 50, 51, length / 2, length - 52, length - 51, length - 50, length - 2, length - 1 }
                    .Where(i => i >= 0 && i < length).Distinct();
            foreach (var index in indices)
            {
                var (trimmed, at) = PlaybackRules.TrimQueue(queue, index);
                var what = $"length={length} index={index}";
                Assert.True(trimmed.Length <= PlaybackRules.QueueCap, $"{what}: {trimmed.Length} ids");
                Assert.True(at >= 0 && at < trimmed.Length && trimmed[at] == queue[index], $"{what}: current song lost");
                var offset = trimmed.Length == 0 ? 0 : trimmed[0] - 10_000;
                Assert.True(trimmed.SequenceEqual(queue.Skip(offset).Take(trimmed.Length)), $"{what}: not a contiguous slice");
                if (length <= PlaybackRules.QueueCap)
                    Assert.True(ReferenceEquals(trimmed, queue) && at == index, $"{what}: a queue under the cap moved");
                else
                {
                    Assert.True(at == Math.Min(index, PlaybackRules.QueueHistory), $"{what}: kept {at} played ids");
                    Assert.True(trimmed.Length == Math.Min(PlaybackRules.QueueCap, length - (index - at)), $"{what}: dropped upcoming ids under the cap");
                }
                Assert.True(PlaybackRules.TrimQueue(trimmed, at) is var again && ReferenceEquals(again.Queue, trimmed) && again.Index == at,
                    $"{what}: trimming twice moved the queue");
                cases++;
            }
        }
        Assert.True(cases > 12_000, $"only {cases} cases");
    }

    // ── Counterexample: Project's overrun arithmetic is unchecked ────────────────────────────────

    [Fact(Skip = "counterexample: a report with durationMs >= ~2.6e14 or a tiny positive playbackRate makes Project throw "
        + "(DateTime/TimeSpan overflow); pinned by " + nameof(A_huge_duration_or_tiny_rate_makes_Project_throw))]
    public void Project_is_total_over_every_value_the_report_normalisers_admit()
    {
        var now = Reported + TimeSpan.FromSeconds(1);
        foreach (var duration in new[] { PlaybackRules.NormalizeDuration(3e14), PlaybackRules.NormalizeDuration(1e300) })
            PlaybackRules.Project(0, Reported, duration, true, 1.0, now, null);
        PlaybackRules.Project(0, Reported, 200_000, true, PlaybackRules.NormalizeRate(1e-12), now, null);
    }

    [Fact]
    public void A_huge_duration_or_tiny_rate_makes_Project_throw()
    {
        var now = Reported + TimeSpan.FromSeconds(1);
        Assert.True(PlaybackRules.NormalizeDuration(1e300) > 4e18);
        Assert.Equal(1e-12, PlaybackRules.NormalizeRate(1e-12));

        PlaybackRules.Project(0, Reported, PlaybackRules.NormalizeDuration(2.5e14), true, 1.0, now, null);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PlaybackRules.Project(0, Reported, PlaybackRules.NormalizeDuration(2.6e14), true, 1.0, now, null));
        Assert.Throws<OverflowException>(() =>
            PlaybackRules.Project(0, Reported, PlaybackRules.NormalizeDuration(1e300), true, 1.0, now, null));
        Assert.Throws<OverflowException>(() =>
            PlaybackRules.Project(0, Reported, 200_000, true, PlaybackRules.NormalizeRate(1e-12), now, null));
    }

    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        public void Fire() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>A clock that hands its timers to the test, so the flush loop ticks on demand.</summary>
    private sealed class TickingClock(DateTimeOffset start) : TimeProvider
    {
        public List<ManualTimer> Timers { get; } = [];
        public override DateTimeOffset GetUtcNow() => start;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state);
            Timers.Add(timer);
            return timer;
        }
    }

    [Fact(Skip = "counterexample: one member's report with durationMs=1e300 faults PlaybackSessionFlushService.ExecuteAsync "
        + "(TakeDirty throws outside its try), which with the default BackgroundServiceExceptionBehavior stops the host; pinned by "
        + nameof(One_accounts_report_with_a_huge_duration_poisons_sweep_and_kills_the_flush_loop))]
    public async Task A_report_can_never_stop_the_flush_loop_or_other_accounts_sweep()
    {
        var clock = new TickingClock(PlaybackTestKit.Start);
        var store = new InMemoryPlaybackSessionStore();
        var coordinator = new PlaybackCoordinator(store, clock, NullLogger<PlaybackCoordinator>.Instance);
        await coordinator.ReportAsync(PlaybackTestKit.Bob,
            PlaybackTestKit.Report(PlaybackTestKit.Phone, claim: true, queue: [1], durationMs: (long)1e15), CancellationToken.None);
        coordinator.Sweep();
        await new PlaybackSessionFlushService(coordinator, store, clock, NullLogger<PlaybackSessionFlushService>.Instance)
            .FlushAsync(includePlaying: false, CancellationToken.None);
    }

    [Fact]
    public async Task One_accounts_report_with_a_huge_duration_poisons_sweep_and_kills_the_flush_loop()
    {
        var clock = new TickingClock(PlaybackTestKit.Start);
        var store = new InMemoryPlaybackSessionStore();
        var coordinator = new PlaybackCoordinator(store, clock, NullLogger<PlaybackCoordinator>.Instance);
        var report = PlaybackTestKit.Report(PlaybackTestKit.Phone, claim: true, queue: [1], durationMs: null) with { DurationMs = 1e300 };

        await Assert.ThrowsAsync<OverflowException>(() => coordinator.ReportAsync(PlaybackTestKit.Bob, report, CancellationToken.None));
        await Assert.ThrowsAsync<OverflowException>(() => coordinator.GetSnapshotAsync(PlaybackTestKit.Bob, CancellationToken.None));
        Assert.Throws<OverflowException>(coordinator.Sweep);
        Assert.Throws<OverflowException>(() => coordinator.TakeDirty());

        var service = new PlaybackSessionFlushService(coordinator, store, clock, NullLogger<PlaybackSessionFlushService>.Instance);
        await service.StartAsync(CancellationToken.None);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Timers.Count == 0 && waited.Elapsed < TimeSpan.FromSeconds(2))
            await Task.Delay(5);
        Assert.Single(clock.Timers).Fire();
        var loop = service.ExecuteTask!;
        var finished = await Task.WhenAny(loop, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.Same(loop, finished);
        Assert.IsType<OverflowException>(loop.Exception?.InnerException);
    }
}
