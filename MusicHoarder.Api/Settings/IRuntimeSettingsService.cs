using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Settings;

/// <summary>
/// Read/write access to the small subset of <see cref="MusicEnricherOptions"/> that the Settings UI
/// can mutate at runtime. The DB row overlays the bound configuration; any null column falls back to
/// the configured value.
/// </summary>
public interface IRuntimeSettingsService
{
    Task<EffectiveSettings> GetAsync(CancellationToken ct = default);

    Task<EffectiveSettings> UpdateAsync(RuntimeSettingsUpdate update, CancellationToken ct = default);
}

public sealed record EffectiveSettings(
    bool EnableAcoustIdProvider,
    bool EnableMusicBrainzWebProvider,
    bool EnableSpotifyApiProvider,
    bool EnableTrackerProvider,
    bool EnableDeezerProvider,
    bool EnableAppleMusicProvider,
    bool QualityGradingEnabled,
    bool AutoDownloadWishlist,
    bool AlbumCompletionEnabled,
    bool ReleaseStagedSourcesEnabled,
    DateTime? UpdatedAtUtc,
    bool LyricsAutoSyncEnabled = false,
    bool LyricsAutoSyncChosen = false,
    bool AutoDownloadMusicVideos = false,
    bool AutomaticExplicitUpgradesEnabled = true,
    bool SetupWizardCompleted = false,
    LibraryPathTemplate? ChosenLibraryPath = null)
{
    /// <summary>How folders and files in the destination are named.</summary>
    public LibraryPathTemplate LibraryPath => ChosenLibraryPath ?? LibraryPathTemplate.Default;
}

/// <summary>
/// All fields optional; null means "leave the existing override in place". Callers that need to
/// explicitly clear an override should pass the configured default (see <see cref="MusicEnricherOptions"/>).
/// </summary>
public sealed record RuntimeSettingsUpdate
{
    public bool? EnableAcoustIdProvider { get; init; }
    public bool? EnableMusicBrainzWebProvider { get; init; }
    public bool? EnableSpotifyApiProvider { get; init; }
    public bool? EnableTrackerProvider { get; init; }
    public bool? EnableDeezerProvider { get; init; }
    public bool? EnableAppleMusicProvider { get; init; }
    public bool? QualityGradingEnabled { get; init; }
    public bool? AutoDownloadWishlist { get; init; }
    public bool? AlbumCompletionEnabled { get; init; }
    public bool? ReleaseStagedSourcesEnabled { get; init; }
    public bool? LyricsAutoSyncEnabled { get; init; }
    public bool? AutoDownloadMusicVideos { get; init; }
    public bool? AutomaticExplicitUpgradesEnabled { get; init; }
    public bool? SetupWizardCompleted { get; init; }
    public LibraryPathTemplate? LibraryPath { get; init; }
}
