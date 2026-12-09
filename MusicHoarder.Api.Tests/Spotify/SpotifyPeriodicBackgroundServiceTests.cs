using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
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
    public async Task ExecuteAsync_WhenWorkThrowsOperationCanceledException_ExitsImmediatelyWithoutPostTickDelay()
    {
        await using var sp = BuildServices(seedConnected: true);
        var logs = new ListLoggerProvider();
        var delays = new List<TimeSpan>();

        var service = new TestPeriodicService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            logs.CreateLogger("test"),
            period: TimeSpan.FromMinutes(15),
            startupDelay: TimeSpan.FromSeconds(5),
            onDelay: (d, _) => { delays.Add(d); return Task.CompletedTask; },
            onWork: (_, _) => throw new OperationCanceledException());

        await service.RunAsync(CancellationToken.None);

        Assert.Equal([TimeSpan.FromSeconds(5)], delays);
        Assert.Empty(logs.Lines);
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

    [Fact]
    public async Task ExecuteAsync_WhenWorkThrowsSpotifyRateLimitException_LogsWarningAndContinues()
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
                    throw new SpotifyRateLimitException("too many requests");

                cts.Cancel();
                return Task.CompletedTask;
            });

        await service.RunAsync(cts.Token);

        Assert.Equal(2, attempts);
        var line = Assert.Single(logs.Lines);
        Assert.Contains("Test rate limit message", line);
        Assert.Contains("too many requests", line);
    }

    [Fact]
    public async Task ExecuteAsync_WhenWorkThrowsUnexpectedException_LogsErrorAndContinues()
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
                    throw new InvalidOperationException("boom");

                cts.Cancel();
                return Task.CompletedTask;
            });

        await service.RunAsync(cts.Token);

        Assert.Equal(2, attempts);
        var line = Assert.Single(logs.Lines);
        Assert.Contains("Test failure message", line);
        Assert.Contains("boom", line);
    }

    [Fact]
    public async Task ExecuteAsync_WhenCanceledDuringPostTickDelay_ExitsCleanly()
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
            startupDelay: TimeSpan.FromSeconds(5),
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

        Assert.Equal(1, workCount);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(15)], delays);
        Assert.Empty(logs.Lines);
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
            sp.GetRequiredService<IServiceScopeFactory>(), opts, logger, (_, _) => Task.CompletedTask);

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
            sp.GetRequiredService<IServiceScopeFactory>(), opts, logger, (_, _) => Task.CompletedTask);

        await service.RunAsync(CancellationToken.None);

        var line = Assert.Single(logs.Lines);
        Assert.Equal("Playlist export background run is disabled (MusicEnricher:PlaylistExportIntervalMinutes = 0)", line);
    }

    [Fact]
    public async Task PlaylistExportBackgroundService_RunsExportWithExpectedDelayAndLogMessages()
    {
        var exportService = new FakePlaylistExportService();
        await using var sp = BuildServices(
            seedConnected: true,
            configureServices: s => s.AddScoped<IPlaylistExportService>(_ => exportService));
        var logs = new ListLoggerProvider();
        var logger = CreateTypedLogger<PlaylistExportBackgroundService>(logs);
        var opts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            EnablePlaylistExport = true,
            PlaylistExportIntervalMinutes = 30,
        });

        var delays = new List<TimeSpan>();
        using var cts = new CancellationTokenSource();
        var service = new TestablePlaylistExportBackgroundService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            opts,
            logger,
            (d, _) =>
            {
                delays.Add(d);
                if (delays.Count == 4)
                {
                    cts.Cancel();
                    return Task.FromCanceled(cts.Token);
                }

                return Task.CompletedTask;
            });

        exportService.Failures.Enqueue(new SpotifyRateLimitException("rate-limited"));
        exportService.Failures.Enqueue(new InvalidOperationException("export-failed"));

        await service.RunAsync(cts.Token);

        Assert.Equal(3, exportService.CallCount);
        Assert.Equal(
            [TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30)],
            delays);
        Assert.Equal(2, logs.Lines.Count);
        Assert.Contains("Spotify rate limited during playlist export; will retry on next interval", logs.Lines[0]);
        Assert.Contains("Playlist export background run failed", logs.Lines[1]);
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
            sp.GetRequiredService<IServiceScopeFactory>(), opts, logger, (_, _) => Task.CompletedTask);

        await service.RunAsync(CancellationToken.None);

        var line = Assert.Single(logs.Lines);
        Assert.Equal("Spotify library match background sync is disabled (Spotify:LibraryMatchSyncIntervalMinutes = 0)", line);
    }

    [Fact]
    public async Task SpotifyLibraryMatchBackgroundService_RunsSyncWithExpectedDelayAndLogMessages()
    {
        var comparisonService = new FakeSpotifyLibraryComparisonService();
        await using var sp = BuildServices(
            seedConnected: true,
            configureServices: s => s.AddSingleton<ISpotifyLibraryComparisonService>(comparisonService));
        var logs = new ListLoggerProvider();
        var logger = CreateTypedLogger<SpotifyLibraryMatchBackgroundService>(logs);
        var opts = Microsoft.Extensions.Options.Options.Create(new SpotifyOptions
        {
            LibraryMatchSyncIntervalMinutes = 25,
        });

        var delays = new List<TimeSpan>();
        using var cts = new CancellationTokenSource();
        var service = new TestableSpotifyLibraryMatchBackgroundService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            opts,
            logger,
            (d, _) =>
            {
                delays.Add(d);
                if (delays.Count == 4)
                {
                    cts.Cancel();
                    return Task.FromCanceled(cts.Token);
                }

                return Task.CompletedTask;
            });

        comparisonService.Failures.Enqueue(new SpotifyRateLimitException("rate-limited"));
        comparisonService.Failures.Enqueue(new InvalidOperationException("sync-failed"));

        await service.RunAsync(cts.Token);

        Assert.Equal(3, comparisonService.CallCount);
        Assert.Equal(
            [TimeSpan.FromSeconds(45), TimeSpan.FromMinutes(25), TimeSpan.FromMinutes(25), TimeSpan.FromMinutes(25)],
            delays);
        Assert.Equal(2, logs.Lines.Count);
        Assert.Contains("Spotify rate limited during library match sync; will retry on next interval", logs.Lines[0]);
        Assert.Contains("Spotify library match background sync failed", logs.Lines[1]);
    }

    private static ServiceProvider BuildServices(
        bool seedConnected,
        bool includeAnonymousUserAccessor = false,
        Action<IServiceCollection>? configureServices = null)
    {
        var dbName = Guid.NewGuid().ToString("N");
        var services = new ServiceCollection();
        if (includeAnonymousUserAccessor)
            services.AddScoped<ICurrentUserAccessor, AnonymousCurrentUserAccessor>();

        services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(dbName));
        configureServices?.Invoke(services);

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

    private sealed class AnonymousCurrentUserAccessor : ICurrentUserAccessor
    {
        public CurrentUser? User => null;
        public Guid UserId => Guid.Empty;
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
        ILogger<PlaylistExportBackgroundService> logger,
        Func<TimeSpan, CancellationToken, Task> onDelay)
        : PlaylistExportBackgroundService(scopeFactory, options, logger)
    {
        protected override Task DelayAsync(TimeSpan delay, CancellationToken ct) => onDelay(delay, ct);

        public Task RunAsync(CancellationToken ct) => ExecuteAsync(ct);
    }

    private sealed class TestableSpotifyLibraryMatchBackgroundService(
        IServiceScopeFactory scopeFactory,
        IOptions<SpotifyOptions> options,
        ILogger<SpotifyLibraryMatchBackgroundService> logger,
        Func<TimeSpan, CancellationToken, Task> onDelay)
        : SpotifyLibraryMatchBackgroundService(scopeFactory, options, logger)
    {
        protected override Task DelayAsync(TimeSpan delay, CancellationToken ct) => onDelay(delay, ct);

        public Task RunAsync(CancellationToken ct) => ExecuteAsync(ct);
    }

    private sealed class FakePlaylistExportService : IPlaylistExportService
    {
        public int CallCount { get; private set; }
        public Queue<Exception> Failures { get; } = new();

        public Task<PlaylistExportResult> RunExportAsync(CancellationToken ct = default)
        {
            CallCount++;
            if (Failures.TryDequeue(out var ex))
                throw ex;

            return Task.FromResult(new PlaylistExportResult(true, 0, 0, 0, []));
        }

        public Task<ExportedPlaylist> SubscribeAsync(
            ExportedPlaylistKind kind, string? spotifyPlaylistId, string name, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<bool> UnsubscribeAsync(int id, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<ExportedPlaylist>> ListSubscriptionsAsync(CancellationToken ct = default) =>
            throw new NotImplementedException();
    }

    private sealed class FakeSpotifyLibraryComparisonService : ISpotifyLibraryComparisonService
    {
        public int CallCount { get; private set; }
        public Queue<Exception> Failures { get; } = new();

        public Task SyncLikedSongsMatchesAsync(CancellationToken ct = default)
        {
            CallCount++;
            if (Failures.TryDequeue(out var ex))
                throw ex;

            return Task.CompletedTask;
        }

        public Task<SpotifyComparisonResponse> CompareAsync(
            int offset = 0, int limit = 50, ComparisonMatchStatus? matchStatus = null, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<SpotifyComparisonSummaryResponse> GetSummaryAsync(CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<IReadOnlyDictionary<string, SpotifyLibraryMatchInfo>> UpsertMatchesForTracksAsync(
            IReadOnlyList<SpotifyTrackItem> tracks, string source, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<SpotifyTrackItem>> AttachLibraryMatchesAsync(
            IReadOnlyList<SpotifyTrackItem> tracks, CancellationToken ct = default) =>
            throw new NotImplementedException();
    }
}
