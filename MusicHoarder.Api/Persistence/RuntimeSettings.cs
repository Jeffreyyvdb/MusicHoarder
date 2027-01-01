namespace MusicHoarder.Api.Persistence;

/// <summary>
/// Singleton row holding the subset of <see cref="Options.MusicEnricherOptions"/> (and
/// <see cref="Options.QualityGradingOptions"/>) values that can be tweaked at runtime from the
/// Settings UI. Any field left null falls back to the bound configuration value: an environment
/// variable or user secret when there is one, else the default in the options class.
/// </summary>
public class RuntimeSettings
{
    public int Id { get; set; }

    public bool? EnableAcoustIdProvider { get; set; }
    public bool? EnableMusicBrainzWebProvider { get; set; }
    public bool? EnableSpotifyApiProvider { get; set; }
    public bool? EnableTrackerProvider { get; set; }
    public bool? EnableDeezerProvider { get; set; }
    public bool? EnableAppleMusicProvider { get; set; }

    /// <summary>Overlays <see cref="Options.QualityGradingOptions.Enabled"/> — the AI quality grader master switch.</summary>
    public bool? QualityGradingEnabled { get; set; }

    /// <summary>
    /// Overlays <see cref="Options.MusicEnricherOptions.AutoDownloadWishlist"/> — when true the download
    /// worker auto-sweeps Pending wishlist items in the background instead of waiting for the explicit
    /// <c>POST /api/wishlist/download</c> trigger. Lets the owner flip auto-download from the Wishlist UI.
    /// </summary>
    public bool? AutoDownloadWishlist { get; set; }

    /// <summary>
    /// Overlays <see cref="Options.MusicEnricherOptions.EnableAlbumCompletion"/> — when true the sweep
    /// queues the missing tracks of albums the owner already holds part of. In the DB rather than only
    /// in config so the owner can opt in (and back out) without a redeploy. The hard gate is
    /// EnableWishlistDownloads.
    /// </summary>
    public bool? AlbumCompletionEnabled { get; set; }

    /// <summary>
    /// Overlays <see cref="Options.MusicEnricherOptions.ReleaseStagedSourcesAfterBuild"/> — when true
    /// the hourly sweep deletes a download's staged copy once its library copy has been verified, so
    /// downloads stop being stored twice. In the DB so the owner can opt in (and back out) from the
    /// Settings UI without a redeploy; the hard gate is still a configured download directory.
    /// </summary>
    public bool? ReleaseStagedSourcesEnabled { get; set; }

    /// <summary>
    /// Overlays <see cref="Options.LyricsTimingOptions.EnableAutoSync"/>: whether the background sweep gives
    /// songs with no LRC AI-timed lyrics. It sends whole songs to the transcription provider, which costs money
    /// on a paid one, so it starts off and the web app asks the admin once (while this and the config value are
    /// both unset); the answer is stored here and can be changed in Settings.
    /// </summary>
    public bool? LyricsAutoSyncEnabled { get; set; }

    /// <summary>
    /// Overlays <see cref="Options.MusicEnricherOptions.AutoDownloadMusicVideos"/>: whether the candidate
    /// prefetch downloads a music video by itself when it is confident it is the song's own moving clip.
    /// In the DB so the owner can turn it on (and off) from Settings without a redeploy.
    /// </summary>
    public bool? AutoDownloadMusicVideos { get; set; }

    /// <summary>
    /// Overlays <see cref="Options.MusicEnricherOptions.EnableAutomaticExplicitUpgrades"/>: whether the
    /// background sweep automatically replaces managed clean edits with their explicit original.
    /// Null falls back to the configured option value.
    /// </summary>
    public bool? AutomaticExplicitUpgradesEnabled { get; set; }

    /// <summary>
    /// Whether the guided post-admin setup wizard has been completed or dismissed for this instance.
    /// Admins can still re-open <c>/setup</c> from Settings at any time.
    /// </summary>
    public bool? SetupWizardCompleted { get; set; }

    /// <summary>
    /// Overlays <see cref="Options.MusicEnricherOptions.LibraryPathTemplate"/>: how folders and files
    /// in the destination are named. Changing it makes the library builder move the files already there.
    /// </summary>
    public string? LibraryPathTemplate { get; set; }

    public DateTime? UpdatedAtUtc { get; set; }
}
