using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Spotify;

public class SpotifyPeriodicBackgroundServiceTests
{
    [Fact]
    public async Task ExecuteAsync_WhenTryGetPeriodReturnsFalse_ExitsWithoutDelayOrWork()
    {
        await using var sp = BuildServices(seedConnected: true);
        var logs = new ListLoggerProvider();
        var delays = new List<TimeSpan>();
        var workCount = 0;

        var service = new TestPeriodicService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            logs.CreateLogger("test"),
            period: null,
            startupDelay: TimeSpan.FromSeconds(30),
            onDelay: (d, _) => { delays.Add(d); return Task.CompletedTask; },
            onWork: (_, _) => { workCount++; return Task.CompletedTask; });

        await service.RunAsync(CancellationToken.None);

        Assert.Empty(delays);
        Assert.Equal(0, workCount);
        Assert.Empty(logs.Lines);
    }

    [Fact]
    public async Task ExecuteAsync_WhenCanceledDuringStartupDelay_ExitsWithoutRunningWork()
    {
        await using var sp = BuildServices(seedConnected: true);
        var logs = new ListLoggerProvider();
        var delays = new List<TimeSpan>();
        var workCount = 0;
        using var cts = new CancellationTokenSource();

        var service = new TestPeriodicService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            logs.CreateLogger("test"),
            period: TimeSpan.FromMinutes(15),
            startupDelay: TimeSpan.FromSeconds(45),
            onDelay: (d, ct) =>
            {
                delays.Add(d);
                cts.Cancel();
                return Task.FromCanceled(cts.Token);
            },
            onWork: (_, _) => { workCount++; return Task.CompletedTask; });

        await service.RunAsync(cts.Token);

        Assert.Equal([TimeSpan.FromSeconds(45)], delays);
        Assert.Equal(0, workCount);
        Assert.Empty(logs.Lines);
    }

    [Theory]
    [InlineData(false, null, null)]
    [InlineData(true, "", "refresh-token")]
    [InlineData(true, "access-token", "")]
    public async Task ExecuteAsync_WhenSpotifyNotConnected_SkipsWorkAndWaitsPeriod(
        bool seedRow, string? accessToken, string? refreshToken)
    {
        await using var sp = BuildServices(seedConnected: false);
        if (seedRow)
        {
            using var scope = sp.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            db.SpotifySettings.Add(new SpotifySettings
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                AccessToken = accessToken,
                RefreshToken = refreshToken,
            });
            await db.SaveChangesAsync();
        }

        var logs = new ListLoggerProvider();
        var delays = new List<TimeSpan>();
        var workCount = 0;
        using var cts = new CancellationTokenSource();

        var service = new TestPeriodicService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            logs.CreateLogger("test"),
            period: TimeSpan.FromMinutes(20),
            startupDelay: TimeSpan.FromSeconds(10),
            onDelay: (d, _) =>
            {
                delays.Add(d);
                if (delays.Count == 2)
                {
                    cts.Cancel();
                    return Task.FromCanceled(cts.Token);
                }

                return Task.CompletedTask;
            },
            onWork: (_, _) => { workCount++; return Task.CompletedTask; });

        await service.RunAsync(cts.Token);

        Assert.Equal([TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(20)], delays);
        Assert.Equal(0, workCount);
        Assert.Empty(logs.Lines);
    }

    [Fact]
    public async Task ExecuteAsync_IgnoresQueryFilters_WhenHostedScopeHasNoHttpUser()
    {
        await using var sp = BuildServices(seedConnected: true, includeAnonymousUserAccessor: true);

        // Confirm the multi-tenant query filter actually hides the owner's row without IgnoreQueryFilters().
        using (var verifyScope = sp.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            Assert.False(await db.SpotifySettings.AnyAsync());
        }

        var logs = new ListLoggerProvider();
        var workCount = 0;
        using var cts = new CancellationTokenSource();

        var service = new TestPeriodicService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            logs.CreateLogger("test"),
            period: TimeSpan.FromMinutes(10),
            startupDelay: TimeSpan.FromSeconds(5),
            onDelay: (_, _) => Task.CompletedTask,
            onWork: (_, _) =>
            {
                workCount++;
                cts.Cancel();
                return Task.CompletedTask;
            });

        await service.RunAsync(cts.Token);

        Assert.Equal(1, workCount);
        Assert.Empty(logs.Lines);
    }

    [Fact]
    public async Task ExecuteAsync_WhenTheAppStopsDuringWork_ExitsWithoutPostTickDelay()
    {
        await using var sp = BuildServices(seedConnected: true);
        using var cts = new CancellationTokenSource();
        var logs = new ListLoggerProvider();
        var delays = new List<TimeSpan>();

        var service = new TestPeriodicService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            logs.CreateLogger("test"),
            period: TimeSpan.FromMinutes(15),
            startupDelay: TimeSpan.FromSeconds(5),
            onDelay: (d, _) => { delays.Add(d); return Task.CompletedTask; },
            onWork: (_, _) =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });

        await service.RunAsync(cts.Token);

        Assert.Equal([TimeSpan.FromSeconds(5)], delays);
        Assert.Empty(logs.Lines);
    }

    [Fact]
    public async Task ExecuteAsync_WhenAnHttpCallTimesOut_LogsAndTriesAgain()
    {
        await using var sp = BuildServices(seedConnected: true);
        using var cts = new CancellationTokenSource();
        var logs = new ListLoggerProvider();
        var attempts = 0;
        var service = new TestPeriodicService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            logs.CreateLogger("test"),
            period: TimeSpan.FromMinutes(15),
            startupDelay: TimeSpan.FromSeconds(5),
            onDelay: (_, _) => Task.CompletedTask,
            onWork: (_, _) =>
            {
                if (++attempts == 1) throw new TaskCanceledException("timeout", new TimeoutException());
                cts.Cancel();
                return Task.CompletedTask;
            });

        await service.RunAsync(cts.Token);

        Assert.Equal(2, attempts);
        Assert.Single(logs.Lines);
    }

    [Fact]
    public async Task ExecuteAsync_WhenWorkThrowsSpotifyNotConnectedException_SwallowsSilentlyAndContinues()
    {
        await using var sp = BuildServices(seedConnected: true);
        var logs = new ListLoggerProvider();
        var delays = new List<TimeSpan>();
        var attempts = 0;
        using var cts = new CancellationTokenSource();

        var service = new TestPeriodicService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            logs.CreateLogger("test"),
            period: TimeSpan.FromMinutes(15),
            startupDelay: TimeSpan.FromSeconds(5),
            onDelay: (d, _) =>
            {
                delays.Add(d);
                return Task.CompletedTask;
            },
            onWork: (_, _) =>
            {
                attempts++;
                if (attempts == 1)
                    throw new SpotifyNotConnectedException();

                cts.Cancel();
                return Task.CompletedTask;
            });

        await service.RunAsync(cts.Token);

        Assert.Equal(2, attempts);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(15)], delays);
        Assert.Empty(logs.Lines);
    }

    [Theory]
    [InlineData(true, "Test rate limit message", "too many requests")]
    [InlineData(false, "Test failure message", "boom")]
    public async Task ExecuteAsync_WhenWorkThrows_LogsTheMessageAndContinues(
        bool rateLimited, string message, string exceptionText)
    {
        await using var sp = BuildServices(seedConnected: true);
        var logs = new ListLoggerProvider();
        var attempts = 0;
        using var cts = new CancellationTokenSource();

        var service = new TestPeriodicService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            logs.CreateLogger("test"),
            period: TimeSpan.FromMinutes(15),
            startupDelay: TimeSpan.FromSeconds(5),
            onDelay: (_, _) => Task.CompletedTask,
            onWork: (_, _) =>
            {
                attempts++;
                if (attempts == 1)
                    throw rateLimited
                        ? new SpotifyRateLimitException(exceptionText)
                        : new InvalidOperationException(exceptionText);

                cts.Cancel();
                return Task.CompletedTask;
            });

        await service.RunAsync(cts.Token);

        Assert.Equal(2, attempts);
        var line = Assert.Single(logs.Lines);
        Assert.Contains(message, line);
        Assert.Contains(exceptionText, line);
    }

    [Fact]
    public async Task PlaylistExportBackgroundService_WhenExportDisabled_LogsAndExits()
    {
        await using var sp = BuildServices(seedConnected: true);
        var logs = new ListLoggerProvider();
        var logger = CreateTypedLogger<PlaylistExportBackgroundService>(logs);
        var opts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            EnablePlaylistExport = false,
            PlaylistExportIntervalMinutes = 60,
        });

        var service = new TestablePlaylistExportBackgroundService(
            sp.GetRequiredService<IServiceScopeFactory>(), opts, logger);

        await service.RunAsync(CancellationToken.None);

        var line = Assert.Single(logs.Lines);
        Assert.Equal("Playlist export is disabled (MusicEnricher:EnablePlaylistExport = false)", line);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task PlaylistExportBackgroundService_WhenIntervalNonPositive_LogsAndExits(int intervalMinutes)
    {
        await using var sp = BuildServices(seedConnected: true);
        var logs = new ListLoggerProvider();
        var logger = CreateTypedLogger<PlaylistExportBackgroundService>(logs);
        var opts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            EnablePlaylistExport = true,
            PlaylistExportIntervalMinutes = intervalMinutes,
        });

        var service = new TestablePlaylistExportBackgroundService(
            sp.GetRequiredService<IServiceScopeFactory>(), opts, logger);

        await service.RunAsync(CancellationToken.None);

        var line = Assert.Single(logs.Lines);
        Assert.Equal("Playlist export background run is disabled (MusicEnricher:PlaylistExportIntervalMinutes = 0)", line);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    public async Task SpotifyLibraryMatchBackgroundService_WhenIntervalNonPositive_LogsAndExits(int intervalMinutes)
    {
        await using var sp = BuildServices(seedConnected: true);
        var logs = new ListLoggerProvider();
        var logger = CreateTypedLogger<SpotifyLibraryMatchBackgroundService>(logs);
        var opts = Microsoft.Extensions.Options.Options.Create(new SpotifyOptions
        {
            LibraryMatchSyncIntervalMinutes = intervalMinutes,
        });

        var service = new TestableSpotifyLibraryMatchBackgroundService(
            sp.GetRequiredService<IServiceScopeFactory>(), opts, new StaticProviderRegistry(), logger);

        await service.RunAsync(CancellationToken.None);

        var line = Assert.Single(logs.Lines);
        Assert.Equal("Spotify library match background sync is disabled (Spotify:LibraryMatchSyncIntervalMinutes = 0)", line);
    }

    [Fact]
    public async Task SpotifyLibraryMatchBackgroundService_WhenAutoLikeIsTurnedOnBetweenSweeps_SweepsAtOnce()
    {
        var sweeps = new SweepRecorder();
        await using var sp = BuildServices(seedConnected: true, comparison: sweeps);
        var scopes = sp.GetRequiredService<IServiceScopeFactory>();
        var registry = new ProviderRegistry(scopes,
        [
            Module(ProviderModuleIds.IntegrationSpotifyAutoLike),
            Module(ProviderModuleIds.IntegrationNavidrome),
        ]);
        var service = new TestableSpotifyLibraryMatchBackgroundService(
            scopes, Microsoft.Extensions.Options.Options.Create(new SpotifyOptions()), registry,
            CreateTypedLogger<SpotifyLibraryMatchBackgroundService>(new ListLoggerProvider()));

        using var stop = new CancellationTokenSource();
        var run = service.RunAsync(stop.Token);
        await sweeps.NextAsync();

        await registry.SetEnabledAsync(ProviderModuleIds.IntegrationNavidrome, true);
        Assert.False(await sweeps.ComesWithinAsync(TimeSpan.FromMilliseconds(200)));

        await registry.SetEnabledAsync(ProviderModuleIds.IntegrationSpotifyAutoLike, true);
        await sweeps.NextAsync();

        await stop.CancelAsync();
        await run;

        static ProviderModuleDescriptor Module(string id) => new(
            id, ProviderCategory.Integrations, id, "", () => 100, () => false, supportsOrdering: false);
    }

    private sealed class SweepRecorder : ISpotifyLibraryComparisonService
    {
        private readonly SemaphoreSlim _sweeps = new(0);

        public async Task NextAsync() => Assert.True(await ComesWithinAsync(TimeSpan.FromSeconds(10)));

        public Task<bool> ComesWithinAsync(TimeSpan time) => _sweeps.WaitAsync(time);

        public Task SyncLikedSongsMatchesAsync(CancellationToken ct = default)
        {
            _sweeps.Release();
            return Task.CompletedTask;
        }

        public Task<IReadOnlyDictionary<string, SpotifyLibraryMatchInfo>> UpsertMatchesForTracksAsync(
            IReadOnlyList<SpotifyTrackItem> tracks, string source, TrackIndex? preloadedIndex, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<SpotifyTrackItem>> AttachLibraryMatchesAsync(
            IReadOnlyList<SpotifyTrackItem> tracks, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<TrackIndex> LoadTrackIndexAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static ServiceProvider BuildServices(
        bool seedConnected,
        bool includeAnonymousUserAccessor = false,
        ISpotifyLibraryComparisonService? comparison = null)
    {
        var dbName = Guid.NewGuid().ToString("N");
        var services = new ServiceCollection();
        if (includeAnonymousUserAccessor)
            services.AddScoped<ICurrentUserAccessor, TestCurrentUserAccessor>();

        if (comparison is not null)
            services.AddSingleton(comparison);

        services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(dbName));

        var sp = services.BuildServiceProvider();
        if (seedConnected)
        {
            using var scope = sp.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            db.SpotifySettings.Add(new SpotifySettings
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                AccessToken = "access-token",
                RefreshToken = "refresh-token",
            });
            db.SaveChanges();
        }

        return sp;
    }

    private static ILogger<T> CreateTypedLogger<T>(ListLoggerProvider provider)
    {
        using var factory = LoggerFactory.Create(b => b.AddProvider(provider));
        return factory.CreateLogger<T>();
    }

    private sealed class TestPeriodicService(
        IServiceScopeFactory scopeFactory,
        ILogger logger,
        TimeSpan? period,
        TimeSpan startupDelay,
        Func<TimeSpan, CancellationToken, Task> onDelay,
        Func<IServiceProvider, CancellationToken, Task> onWork)
        : SpotifyPeriodicBackgroundService(scopeFactory, logger)
    {
        protected override TimeSpan StartupDelay => startupDelay;

        protected override string RateLimitLogMessage => "Test rate limit message";

        protected override string FailureLogMessage => "Test failure message";

        protected override bool TryGetPeriod(out TimeSpan result)
        {
            if (period is { } value)
            {
                result = value;
                return true;
            }

            result = default;
            return false;
        }

        protected override Task DelayAsync(TimeSpan delay, CancellationToken ct) => onDelay(delay, ct);

        protected override Task ExecuteScopedAsync(IServiceProvider services, CancellationToken ct) => onWork(services, ct);

        public Task RunAsync(CancellationToken ct) => ExecuteAsync(ct);
    }

    private sealed class TestablePlaylistExportBackgroundService(
        IServiceScopeFactory scopeFactory,
        IOptions<MusicEnricherOptions> options,
        ILogger<PlaylistExportBackgroundService> logger)
        : PlaylistExportBackgroundService(scopeFactory, options, logger)
    {
        protected override Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.CompletedTask;

        public Task RunAsync(CancellationToken ct) => ExecuteAsync(ct);
    }

    private sealed class TestableSpotifyLibraryMatchBackgroundService(
        IServiceScopeFactory scopeFactory,
        IOptions<SpotifyOptions> options,
        IProviderRegistry registry,
        ILogger<SpotifyLibraryMatchBackgroundService> logger)
        : SpotifyLibraryMatchBackgroundService(scopeFactory, options, registry, logger)
    {
        protected override TimeSpan StartupDelay => TimeSpan.Zero;

        public Task RunAsync(CancellationToken ct) => ExecuteAsync(ct);
    }
}
