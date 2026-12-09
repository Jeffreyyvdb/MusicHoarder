using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Spotify;

public class SpotifyLikeMirrorBackgroundServiceTests
{
    // ── The numbers production runs on ───────────────────────────────────────

    [Theory]
    [InlineData(0, 2)]
    [InlineData(7, 2)]
    [InlineData(9, 1)]
    public void A_burst_of_wakes_is_waited_on_two_seconds_at_a_time_up_to_ten_seconds(int secondsSinceFirstWake, int expectedWaitSeconds)
    {
        var wait = SpotifyLikeMirrorTiming.Default.DebounceWait(TimeSpan.FromSeconds(secondsSinceFirstWake));

        Assert.Equal(TimeSpan.FromSeconds(expectedWaitSeconds), wait);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(45)]
    public void Ten_seconds_after_its_first_wake_a_burst_no_longer_holds_the_sweep_back(int secondsSinceFirstWake)
    {
        Assert.Null(SpotifyLikeMirrorTiming.Default.DebounceWait(TimeSpan.FromSeconds(secondsSinceFirstWake)));
    }

    [Theory]
    [InlineData(null, 15)]
    [InlineData(1, 15)]
    [InlineData(15, 15)]
    [InlineData(240, 240)]
    public void A_rate_limit_pauses_for_spotifys_retry_after_and_never_less_than_fifteen_minutes(int? retryAfterMinutes, int expectedMinutes)
    {
        TimeSpan? retryAfter = retryAfterMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null;

        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), SpotifyLikeMirrorTiming.Default.RateLimitPause(retryAfter));
    }

    // ── The loop, on a manual clock ──────────────────────────────────────────

    [Fact]
    public async Task Wakes_that_never_stop_do_not_keep_the_sweep_from_running()
    {
        var timing = SpotifyLikeMirrorTiming.Default;
        await using var h = new Harness(likeMirrorIntervalMinutes: 0);
        await h.StartAsync();

        var startup = await h.Clock.WaitForNextTimerAsync();
        Assert.Equal(timing.StartupDelay, startup);
        h.Clock.Advance(startup);

        // First wake starts the 2 s debounce; a new wake every 1 s keeps resetting it until the 10 s cap.
        h.Service.Wake(WellKnownUsers.OwnerId);
        Assert.Equal(timing.Debounce, await h.Clock.WaitForNextTimerAsync());

        TimeSpan lastDebounce = default;
        for (var second = 1; second < 10; second++)
        {
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Empty(h.Spotify.Sweeps);

            h.Service.Wake(WellKnownUsers.OwnerId);
            lastDebounce = await h.Clock.WaitForNextTimerAsync();
        }

        // At 9 s into the burst, the 10 s cap clamps the remaining debounce to 1 s instead of 2 s.
        Assert.Equal(TimeSpan.FromSeconds(1), lastDebounce);
        h.Clock.Advance(lastDebounce);
        await h.Spotify.WaitForSweepsAsync(1);

        Assert.Single(h.Spotify.Sweeps);
        Assert.Equal(timing.StartupDelay + timing.DebounceCap, h.Spotify.Sweeps[0]);
    }

    [Fact]
    public async Task After_a_rate_limit_wakes_do_not_start_a_sweep_before_spotifys_retry_after()
    {
        var timing = SpotifyLikeMirrorTiming.Default;
        var retryAfter = TimeSpan.FromMinutes(30);
        const int intervalMinutes = 60;
        await using var h = new Harness(likeMirrorIntervalMinutes: intervalMinutes);
        h.Spotify.RateLimitFirstSweepFor = retryAfter;
        await h.StartAsync();

        var startup = await h.Clock.WaitForNextTimerAsync();
        Assert.Equal(timing.StartupDelay, startup);
        h.Clock.Advance(startup);
        await h.Spotify.WaitForSweepsAsync(1);

        // Wait until the loop is actually parked in the Retry-After delay before delivering wakes.
        var pause = await h.Clock.WaitForNextTimerAsync();
        Assert.Equal(retryAfter, pause);

        // Deliver wakes across the pause, well past the 10 s debounce cap, stopping 1 ms before Retry-After.
        for (var i = 0; i < 10; i++)
        {
            h.Service.Wake(WellKnownUsers.OwnerId);
            h.Clock.Advance(TimeSpan.FromMinutes(2));
            Assert.Single(h.Spotify.Sweeps);
        }

        h.Clock.Advance(retryAfter - TimeSpan.FromMinutes(20) - TimeSpan.FromMilliseconds(1));
        Assert.Single(h.Spotify.Sweeps);

        h.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await h.Spotify.WaitForSweepsAsync(2);
        Assert.Equal(retryAfter, h.Spotify.Sweeps[1] - h.Spotify.Sweeps[0]);

        // The wakes of the pause were answered by that sweep: once it finishes, the loop waits on the
        // periodic interval rather than arming a 2 s debounce timer for a leftover wake.
        var nextWait = await h.Clock.WaitForNextTimerAsync();
        Assert.Equal(TimeSpan.FromMinutes(intervalMinutes), nextWait);

        h.Clock.Advance(timing.DebounceCap * 2);
        Assert.Equal(2, h.Spotify.Sweeps.Count);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ServiceProvider _services;

        public FakeTimeProvider Clock { get; } = new();
        public CountingSpotify Spotify { get; }
        public SpotifyLikeMirrorBackgroundService Service { get; }

        public Harness(int likeMirrorIntervalMinutes)
        {
            Spotify = new CountingSpotify(Clock);
            var databaseName = Guid.NewGuid().ToString("N");
            _services = new ServiceCollection()
                .AddLogging()
                .AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(databaseName))
                .AddSingleton<ISpotifyApiService>(Spotify)
                .AddSingleton<ISpotifyIsrcResolver, MusicHoarder.Api.Tests.Deezer.FakeSpotifyIsrcResolver>()
                .AddSingleton<IOwnerLookupService, TestOwnerLookupService>()
                .AddScoped<SpotifyLikeMirrorReconciler>()
                .BuildServiceProvider();

            using (var scope = _services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
                db.SpotifySettings.Add(new SpotifySettings
                {
                    OwnerUserId = WellKnownUsers.OwnerId,
                    AccessToken = "a",
                    RefreshToken = "r",
                    GrantedScopes = "user-library-read user-library-modify",
                });
                db.SaveChanges();
            }

            Service = new SpotifyLikeMirrorBackgroundService(
                _services.GetRequiredService<IServiceScopeFactory>(),
                new MutableOptionsMonitor<SpotifyOptions>(new SpotifyOptions { LikeMirrorIntervalMinutes = likeMirrorIntervalMinutes }),
                NullLogger<SpotifyLikeMirrorBackgroundService>.Instance,
                Clock);
        }

        public Task StartAsync() => Service.StartAsync(CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            await Service.StopAsync(CancellationToken.None);
            Service.Dispose();
            await _services.DisposeAsync();
        }
    }

    /// <summary>
    /// A manual <see cref="TimeProvider"/> that drives timers deterministically and lets tests wait until
    /// the background loop has actually armed its next timer before advancing the clock.
    /// </summary>
    private sealed class FakeTimeProvider : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<FakeTimer> _timers = [];
        private readonly List<TimeSpan> _armedDueTimes = [];
        private TaskCompletionSource? _timerArmed;
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private int _observedTimers;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock) return _now;
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            lock (_lock) return _now.Ticks;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            lock (_lock) _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        public async Task<TimeSpan> WaitForNextTimerAsync()
        {
            var index = _observedTimers++;
            while (true)
            {
                Task wait;
                lock (_lock)
                {
                    if (_armedDueTimes.Count > index)
                        return _armedDueTimes[index];

                    _timerArmed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    wait = _timerArmed.Task;
                }

                await wait.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }

        public void Advance(TimeSpan by)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(by, TimeSpan.Zero);

            DateTimeOffset target;
            lock (_lock) target = _now + by;

            while (true)
            {
                FakeTimer? due = null;
                lock (_lock)
                {
                    foreach (var timer in _timers)
                    {
                        if (timer.DueAt is { } dueAt && dueAt <= target && (due is null || dueAt < due.DueAt))
                            due = timer;
                    }

                    if (due is null)
                    {
                        _now = target;
                        return;
                    }

                    _now = due.DueAt!.Value;
                    due.DueAt = due.Period is { } period ? _now + period : null;
                }

                due.Invoke();
            }
        }

        private bool ChangeTimer(FakeTimer timer, TimeSpan dueTime, TimeSpan period)
        {
            TaskCompletionSource? armedWaiter = null;
            lock (_lock)
            {
                if (timer.Disposed)
                    return false;

                timer.Period = period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero ? null : period;
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    timer.DueAt = null;
                }
                else
                {
                    timer.DueAt = _now + dueTime;
                    _armedDueTimes.Add(dueTime);
                    armedWaiter = _timerArmed;
                    _timerArmed = null;
                }
            }

            armedWaiter?.TrySetResult();
            return true;
        }

        private void RemoveTimer(FakeTimer timer)
        {
            lock (_lock)
            {
                timer.Disposed = true;
                timer.DueAt = null;
                _timers.Remove(timer);
            }
        }

        private sealed class FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? DueAt { get; set; }
            public TimeSpan? Period { get; set; }
            public bool Disposed { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period) => owner.ChangeTimer(this, dueTime, period);

            public void Invoke() => callback(state);

            public void Dispose() => owner.RemoveTimer(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>Records when each sweep reached Spotify. With no songs to mirror, binding is all a sweep does.</summary>
    private sealed class CountingSpotify : ISpotifyApiService, ISpotifyLibraryWriter
    {
        private readonly TimeProvider _clock;
        private readonly long _start;
        private readonly Lock _lock = new();
        private readonly List<TimeSpan> _sweeps = [];
        private TaskCompletionSource? _sweepAdded;

        public CountingSpotify(TimeProvider clock)
        {
            _clock = clock;
            _start = clock.GetTimestamp();
        }

        public TimeSpan? RateLimitFirstSweepFor { get; set; }

        public IReadOnlyList<TimeSpan> Sweeps
        {
            get { lock (_lock) return _sweeps.ToList(); }
        }

        public async Task WaitForSweepsAsync(int count)
        {
            while (true)
            {
                Task wait;
                lock (_lock)
                {
                    if (_sweeps.Count >= count)
                        return;

                    _sweepAdded ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    wait = _sweepAdded.Task;
                }

                await wait.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }

        public string AccountId => "me";

        public Task<ISpotifyLibraryWriter> BindLibraryAsync(CancellationToken ct = default)
        {
            int sweep;
            TaskCompletionSource? waiter;
            lock (_lock)
            {
                _sweeps.Add(_clock.GetElapsedTime(_start));
                sweep = _sweeps.Count;
                waiter = _sweepAdded;
                _sweepAdded = null;
            }
            waiter?.TrySetResult();

            return sweep == 1 && RateLimitFirstSweepFor is { } retryAfter
                ? Task.FromException<ISpotifyLibraryWriter>(new SpotifyRateLimitException("slow down", retryAfter))
                : Task.FromResult<ISpotifyLibraryWriter>(this);
        }

        public Task<IReadOnlyList<bool>> ContainsAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SaveAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RemoveAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyLikedSongsResponse> GetLikedSongsAsync(int offset = 0, int limit = 50, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyPlaylistsResponse> GetPlaylistsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyPlaylistTracksResponse> GetPlaylistTracksAsync(string playlistId, int offset = 0, int limit = 50, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyPlaylistLookupResult> GetPlaylistAsync(string playlistId, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
