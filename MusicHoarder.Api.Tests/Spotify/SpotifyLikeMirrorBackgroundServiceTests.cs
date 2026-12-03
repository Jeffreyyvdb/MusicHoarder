using System.Diagnostics;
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

    // ── The loop, on a faster clock ──────────────────────────────────────────

    private static readonly SpotifyLikeMirrorTiming Fast = new(
        StartupDelay: TimeSpan.Zero,
        Debounce: TimeSpan.FromMilliseconds(150),
        DebounceCap: TimeSpan.FromMilliseconds(600),
        RateLimitFloor: TimeSpan.FromMilliseconds(50));

    [Fact]
    public async Task Wakes_that_never_stop_do_not_keep_the_sweep_from_running()
    {
        await using var h = new Harness(Fast);
        await h.StartAsync();

        var deadline = Stopwatch.StartNew();
        while (h.Spotify.Sweeps.Count == 0 && deadline.Elapsed < TimeSpan.FromSeconds(20))
        {
            h.Service.Wake(WellKnownUsers.OwnerId);
            await Task.Delay(20);
        }

        Assert.NotEmpty(h.Spotify.Sweeps);
    }

    [Fact]
    public async Task After_a_rate_limit_wakes_do_not_start_a_sweep_before_spotifys_retry_after()
    {
        var retryAfter = TimeSpan.FromMilliseconds(800);
        await using var h = new Harness(Fast);
        h.Spotify.RateLimitFirstSweepFor = retryAfter;
        await h.StartAsync();

        h.Service.Wake(WellKnownUsers.OwnerId);
        await h.Spotify.WaitForSweepsAsync(1);
        for (var i = 0; i < 10; i++)
        {
            h.Service.Wake(WellKnownUsers.OwnerId);
            await Task.Delay(20);
        }
        await h.Spotify.WaitForSweepsAsync(2);

        // A timer can fire a little early. A sweep started by one of the wakes would come some 500 ms early.
        Assert.True(
            h.Spotify.Sweeps[1] - h.Spotify.Sweeps[0] >= retryAfter - TimeSpan.FromMilliseconds(50),
            $"The second sweep came {(h.Spotify.Sweeps[1] - h.Spotify.Sweeps[0]).TotalMilliseconds} ms after the rate limit.");

        // The wakes of the pause were answered by that sweep: none of them starts another.
        await Task.Delay(Fast.DebounceCap * 2);
        Assert.Equal(2, h.Spotify.Sweeps.Count);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ServiceProvider _services;

        public CountingSpotify Spotify { get; } = new();
        public SpotifyLikeMirrorBackgroundService Service { get; }

        public Harness(SpotifyLikeMirrorTiming timing)
        {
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

            // No periodic sweep: only a wake, or the end of a rate-limit pause, starts one.
            Service = new SpotifyLikeMirrorBackgroundService(
                _services.GetRequiredService<IServiceScopeFactory>(),
                new MutableOptionsMonitor<SpotifyOptions>(new SpotifyOptions { LikeMirrorIntervalMinutes = 0 }),
                NullLogger<SpotifyLikeMirrorBackgroundService>.Instance)
            {
                Timing = timing,
            };
        }

        public Task StartAsync() => Service.StartAsync(CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            await Service.StopAsync(CancellationToken.None);
            Service.Dispose();
            await _services.DisposeAsync();
        }
    }

    /// <summary>Records when each sweep reached Spotify. With no songs to mirror, binding is all a sweep does.</summary>
    private sealed class CountingSpotify : ISpotifyApiService, ISpotifyLibraryWriter
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly List<TimeSpan> _sweeps = [];

        public TimeSpan? RateLimitFirstSweepFor { get; set; }

        public IReadOnlyList<TimeSpan> Sweeps
        {
            get { lock (_sweeps) return _sweeps.ToList(); }
        }

        public async Task WaitForSweepsAsync(int count)
        {
            var deadline = Stopwatch.StartNew();
            while (Sweeps.Count < count)
            {
                Assert.True(deadline.Elapsed < TimeSpan.FromSeconds(20), $"Sweep {count} never started.");
                await Task.Delay(10);
            }
        }

        public string AccountId => "me";

        public Task<ISpotifyLibraryWriter> BindLibraryAsync(CancellationToken ct = default)
        {
            int sweep;
            lock (_sweeps)
            {
                _sweeps.Add(_clock.Elapsed);
                sweep = _sweeps.Count;
            }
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
