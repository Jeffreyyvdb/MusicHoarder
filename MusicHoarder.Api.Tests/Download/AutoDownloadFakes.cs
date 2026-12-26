using MusicHoarder.Api.Library;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Settings;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>Free space as the test says it is; null means "cannot tell".</summary>
public sealed class FakeFreeDiskSpace(long? availableBytes = 500L * 1024 * 1024 * 1024) : IFreeDiskSpace
{
    public long? Available { get; set; } = availableBytes;
    public List<string> Asked { get; } = [];

    public long? AvailableBytes(string directory)
    {
        Asked.Add(directory);
        return Available;
    }
}

/// <summary>Runtime settings with only the automatic-video toggle in play.</summary>
public sealed class FakeRuntimeSettings : IRuntimeSettingsService
{
    public bool AutoDownloadMusicVideos { get; set; }
    public bool QualityGradingEnabled { get; set; }
    public bool AutoDownloadWishlist { get; set; }
    public bool AlbumCompletionEnabled { get; set; }
    public bool AutomaticExplicitUpgradesEnabled { get; set; } = true;
    public LibraryPathTemplate? LibraryPath { get; set; }

    public Task<EffectiveSettings> GetAsync(CancellationToken ct = default) => Task.FromResult(Build());

    public Task<EffectiveSettings> UpdateAsync(RuntimeSettingsUpdate update, CancellationToken ct = default) =>
        Task.FromResult(Build());

    private EffectiveSettings Build() => new(
        EnableAcoustIdProvider: false, EnableMusicBrainzWebProvider: false, EnableSpotifyApiProvider: false,
        EnableTrackerProvider: false, EnableDeezerProvider: false, EnableAppleMusicProvider: false,
        QualityGradingEnabled: QualityGradingEnabled, AutoDownloadWishlist: AutoDownloadWishlist,
        AlbumCompletionEnabled: AlbumCompletionEnabled,
        ReleaseStagedSourcesEnabled: false, UpdatedAtUtc: null,
        AutoDownloadMusicVideos: AutoDownloadMusicVideos,
        AutomaticExplicitUpgradesEnabled: AutomaticExplicitUpgradesEnabled,
        ChosenLibraryPath: LibraryPath);
}
