using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Settings;

namespace MusicHoarder.Api.Tests.Settings;

public class RuntimeSettingsServiceTests
{
    [Fact]
    public async Task QualityGradingEnabled_FallsBackToConfiguredDefault_WhenNoRow()
    {
        var db = NewContext();
        var service = CreateService(db, qualityEnabledDefault: false);

        var effective = await service.GetAsync();

        Assert.False(effective.QualityGradingEnabled);
    }

    [Fact]
    public async Task QualityGradingEnabled_RowOverridesConfiguredDefault()
    {
        var db = NewContext();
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
        var db = NewContext();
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
        var db = NewContext();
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
        var service = CreateService(NewContext(), qualityEnabledDefault: true, autoDownloadMusicVideosConfigured: true);

        Assert.True((await service.GetAsync()).AutoDownloadMusicVideos);
        Assert.False((await service.UpdateAsync(new RuntimeSettingsUpdate { AutoDownloadMusicVideos = false }))
            .AutoDownloadMusicVideos);
    }

    [Fact]
    public async Task LyricsAutoSync_IsOffAndUnchosen_UntilConfiguredOrAnswered()
    {
        var db = NewContext();
        var service = CreateService(db, qualityEnabledDefault: true);

        var unset = await service.GetAsync();
        Assert.False(unset.LyricsAutoSyncEnabled);
        Assert.False(unset.LyricsAutoSyncChosen);

        var answered = await service.UpdateAsync(new RuntimeSettingsUpdate { LyricsAutoSyncEnabled = false });
        Assert.False(answered.LyricsAutoSyncEnabled);
        Assert.True(answered.LyricsAutoSyncChosen);

        var configured = CreateService(NewContext(), qualityEnabledDefault: true, autoSyncConfigured: true);
        Assert.True((await configured.GetAsync()).LyricsAutoSyncEnabled);
        Assert.True((await configured.GetAsync()).LyricsAutoSyncChosen);
    }

    [Fact]
    public async Task AutomaticExplicitUpgradesEnabled_FollowsConfiguredDefault_AndRowOverridesIt()
    {
        var db = NewContext();
        var service = CreateService(db, qualityEnabledDefault: true, automaticExplicitUpgradesConfigured: true);

        Assert.True((await service.GetAsync()).AutomaticExplicitUpgradesEnabled);

        var updated = await service.UpdateAsync(new RuntimeSettingsUpdate { AutomaticExplicitUpgradesEnabled = false });
        Assert.False(updated.AutomaticExplicitUpgradesEnabled);
        Assert.False((await service.GetAsync()).AutomaticExplicitUpgradesEnabled);
        Assert.False(await db.RuntimeSettings.Select(r => r.AutomaticExplicitUpgradesEnabled).SingleAsync());

        var disabledByDefault = CreateService(NewContext(), qualityEnabledDefault: true, automaticExplicitUpgradesConfigured: false);
        Assert.False((await disabledByDefault.GetAsync()).AutomaticExplicitUpgradesEnabled);
    }

    [Fact]
    public async Task TrackFileNameFormat_FollowsTheConfiguredValueUntilTheRowSaysOtherwise()
    {
        var db = NewContext();
        var service = CreateService(db, qualityEnabledDefault: true, trackFileNameFormatConfigured: TrackFileNameFormat.TitleOnly);

        Assert.Equal(TrackFileNameFormat.TitleOnly, (await service.GetAsync()).TrackFileNameFormat);

        await service.UpdateAsync(new RuntimeSettingsUpdate { TrackFileNameFormat = TrackFileNameFormat.Numbered });
        // Saving another setting leaves it alone.
        await service.UpdateAsync(new RuntimeSettingsUpdate { AutoDownloadWishlist = true });

        Assert.Equal(TrackFileNameFormat.Numbered, (await service.GetAsync()).TrackFileNameFormat);
    }

    // --- helpers ---

    private static RuntimeSettingsService CreateService(
        MusicHoarderDbContext db, bool qualityEnabledDefault, bool? autoSyncConfigured = null,
        bool autoDownloadMusicVideosConfigured = false, bool automaticExplicitUpgradesConfigured = true,
        TrackFileNameFormat trackFileNameFormatConfigured = TrackFileNameFormat.Numbered) =>
        new(new FixedScopeFactory(db),
            new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions
            {
                SourceDirectory = "/src",
                DestinationDirectory = "/dst",
                AutoDownloadMusicVideos = autoDownloadMusicVideosConfigured,
                EnableAutomaticExplicitUpgrades = automaticExplicitUpgradesConfigured,
                TrackFileNameFormat = trackFileNameFormatConfigured,
            }),
            new MutableOptionsMonitor<LyricsTimingOptions>(new LyricsTimingOptions { EnableAutoSync = autoSyncConfigured }),
            new ProviderRegistry(new FixedScopeFactory(db),
            [
                new ProviderModuleDescriptor(
                    ProviderModuleIds.AiGradingChat, ProviderCategory.AiGrading, "AI grader", "",
                    () => 100, () => qualityEnabledDefault, supportsOrdering: false, checkReadiness: null),
            ]));
}
