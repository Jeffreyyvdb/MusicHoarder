using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Settings;

namespace MusicHoarder.Api.Tests.Settings;

public class RuntimeSettingsServiceTests
{
    [Fact]
    public async Task QualityGradingEnabled_FallsBackToConfiguredDefault_WhenNoRow()
    {
        var db = CreateDb();
        var service = CreateService(db, qualityEnabledDefault: false);

        var effective = await service.GetAsync();

        Assert.False(effective.QualityGradingEnabled);
    }

    [Fact]
    public async Task QualityGradingEnabled_RowOverridesConfiguredDefault()
    {
        var db = CreateDb();
        // Configured default is on, but the persisted overlay turns it off.
        var service = CreateService(db, qualityEnabledDefault: true);

        var effective = await service.UpdateAsync(new RuntimeSettingsUpdate { QualityGradingEnabled = false });

        Assert.False(effective.QualityGradingEnabled);
        Assert.False((await service.GetAsync()).QualityGradingEnabled);
        Assert.False(await db.RuntimeSettings.Select(r => r.QualityGradingEnabled).SingleAsync());
    }

    [Fact]
    public async Task ReleaseStagedSourcesEnabled_DefaultsOff_AndRowOverridesIt()
    {
        var db = CreateDb();
        var service = CreateService(db, qualityEnabledDefault: true);

        Assert.False((await service.GetAsync()).ReleaseStagedSourcesEnabled);

        var effective = await service.UpdateAsync(new RuntimeSettingsUpdate { ReleaseStagedSourcesEnabled = true });

        Assert.True(effective.ReleaseStagedSourcesEnabled);
        Assert.True((await service.GetAsync()).ReleaseStagedSourcesEnabled);
        Assert.True(await db.RuntimeSettings.Select(r => r.ReleaseStagedSourcesEnabled).SingleAsync());
    }

    [Fact]
    public async Task AutoDownloadMusicVideos_DefaultsOff_AndRowOverridesIt()
    {
        var db = CreateDb();
        var service = CreateService(db, qualityEnabledDefault: true);

        Assert.False((await service.GetAsync()).AutoDownloadMusicVideos);

        var effective = await service.UpdateAsync(new RuntimeSettingsUpdate { AutoDownloadMusicVideos = true });

        Assert.True(effective.AutoDownloadMusicVideos);
        Assert.True((await service.GetAsync()).AutoDownloadMusicVideos);
        Assert.True(await db.RuntimeSettings.Select(r => r.AutoDownloadMusicVideos).SingleAsync());

        Assert.False((await service.UpdateAsync(new RuntimeSettingsUpdate { AutoDownloadMusicVideos = false }))
            .AutoDownloadMusicVideos);
    }

    [Fact]
    public async Task AutoDownloadMusicVideos_FollowsTheConfiguredValueUntilTheRowSaysOtherwise()
    {
        var service = CreateService(CreateDb(), qualityEnabledDefault: true, autoDownloadMusicVideosConfigured: true);

        Assert.True((await service.GetAsync()).AutoDownloadMusicVideos);
        Assert.False((await service.UpdateAsync(new RuntimeSettingsUpdate { AutoDownloadMusicVideos = false }))
            .AutoDownloadMusicVideos);
    }

    [Fact]
    public async Task LyricsAutoSync_IsOffAndUnchosen_UntilConfiguredOrAnswered()
    {
        var db = CreateDb();
        var service = CreateService(db, qualityEnabledDefault: true);

        var unset = await service.GetAsync();
        Assert.False(unset.LyricsAutoSyncEnabled);
        Assert.False(unset.LyricsAutoSyncChosen);

        var answered = await service.UpdateAsync(new RuntimeSettingsUpdate { LyricsAutoSyncEnabled = false });
        Assert.False(answered.LyricsAutoSyncEnabled);
        Assert.True(answered.LyricsAutoSyncChosen);

        var configured = CreateService(CreateDb(), qualityEnabledDefault: true, autoSyncConfigured: true);
        Assert.True((await configured.GetAsync()).LyricsAutoSyncEnabled);
        Assert.True((await configured.GetAsync()).LyricsAutoSyncChosen);
    }

    [Fact]
    public async Task AutomaticExplicitUpgradesEnabled_FollowsConfiguredDefault_AndRowOverridesIt()
    {
        var db = CreateDb();
        var service = CreateService(db, qualityEnabledDefault: true, automaticExplicitUpgradesConfigured: true);

        Assert.True((await service.GetAsync()).AutomaticExplicitUpgradesEnabled);

        var updated = await service.UpdateAsync(new RuntimeSettingsUpdate { AutomaticExplicitUpgradesEnabled = false });
        Assert.False(updated.AutomaticExplicitUpgradesEnabled);
        Assert.False((await service.GetAsync()).AutomaticExplicitUpgradesEnabled);
        Assert.False(await db.RuntimeSettings.Select(r => r.AutomaticExplicitUpgradesEnabled).SingleAsync());

        var disabledByDefault = CreateService(CreateDb(), qualityEnabledDefault: true, automaticExplicitUpgradesConfigured: false);
        Assert.False((await disabledByDefault.GetAsync()).AutomaticExplicitUpgradesEnabled);
    }

    // --- helpers ---

    private static MusicHoarderDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    private static RuntimeSettingsService CreateService(
        MusicHoarderDbContext db, bool qualityEnabledDefault, bool? autoSyncConfigured = null,
        bool autoDownloadMusicVideosConfigured = false, bool automaticExplicitUpgradesConfigured = true) =>
        new(new SimpleScopeFactory(db),
            new TestOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions
            {
                SourceDirectory = "/src",
                DestinationDirectory = "/dst",
                AutoDownloadMusicVideos = autoDownloadMusicVideosConfigured,
                EnableAutomaticExplicitUpgrades = automaticExplicitUpgradesConfigured,
            }),
            new TestOptionsMonitor<QualityGradingOptions>(new QualityGradingOptions { Enabled = qualityEnabledDefault }),
            new TestOptionsMonitor<LyricsTimingOptions>(new LyricsTimingOptions { EnableAutoSync = autoSyncConfigured }));

    private sealed class TestOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class SimpleScopeFactory(MusicHoarderDbContext db) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(new Provider(db));
        private sealed class Scope(IServiceProvider provider) : IServiceScope
        {
            public IServiceProvider ServiceProvider { get; } = provider;
            public void Dispose() { }
        }
        private sealed class Provider(MusicHoarderDbContext db) : IServiceProvider
        {
            public object? GetService(Type serviceType) =>
                serviceType == typeof(MusicHoarderDbContext) ? db : null;
        }
    }
}
