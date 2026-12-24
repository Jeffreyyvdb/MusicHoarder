using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Providers;

/// <summary>
/// Stable identifiers for every runtime-toggleable provider module. Formatted as
/// <c>&lt;category&gt;:&lt;provider&gt;</c> so a single upstream service can be controlled independently
/// per capability.
/// </summary>
public static class ProviderModuleIds
{
    // Song enrichment
    public const string EnrichmentAcoustId = "enrichment:acoustid";
    public const string EnrichmentMusicBrainz = "enrichment:musicbrainz";
    public const string EnrichmentSpotify = "enrichment:spotify";
    public const string EnrichmentDeezer = "enrichment:deezer";
    public const string EnrichmentAppleMusic = "enrichment:apple-music";
    public const string EnrichmentTracker = "enrichment:tracker";
    public const string EnrichmentYeTracker = "enrichment:yetracker";

    // Canonical album tracklists
    public const string TracklistMusicBrainz = "tracklist:musicbrainz";
    public const string TracklistSpotify = "tracklist:spotify";
    public const string TracklistDeezer = "tracklist:deezer";
    public const string TracklistAppleMusic = "tracklist:apple-music";
    public const string TracklistYeTracker = "tracklist:yetracker";

    // Lyrics
    public const string LyricsLrcLib = "lyrics:lrclib";
    public const string LyricsAppleMusic = "lyrics:apple-music";
    public const string LyricsGenius = "lyrics:genius";
    public const string LyricsAiTranscription = "lyrics:ai-transcription";
    public const string LyricsGeminiTranscription = "lyrics:gemini-transcription";
    public const string LyricsAiTranslation = "lyrics:ai-translation";

    // Album covers
    public const string CoverSpotify = "cover:spotify";
    public const string CoverArtArchive = "cover:coverartarchive";
    public const string CoverDeezer = "cover:deezer";
    public const string CoverAppleMusic = "cover:apple-music";

    // Artist portraits
    public const string ArtistImageSpotify = "artist-image:spotify";
    public const string ArtistImageDeezer = "artist-image:deezer";

    // Song downloads
    public const string DownloadSpotiFlac = "download:spotiflac";
    public const string DownloadSlskd = "download:slskd";
    public const string DownloadYtDlp = "download:yt-dlp";

    // Quality upgrades
    public const string UpgradeSpotiFlac = "upgrade:spotiflac";
    public const string UpgradeSlskd = "upgrade:slskd";
    public const string UpgradeYtDlp = "upgrade:yt-dlp";

    // Music videos
    public const string MusicVideoYouTube = "music-video:youtube";

    // Catalog search & previews
    public const string CatalogDeezer = "catalog:deezer";
    public const string CatalogYouTube = "catalog:youtube";

    // Artist discographies & release monitor
    public const string ArtistDiscographyDeezer = "artist-discography:deezer";

    // Clean-edit references
    public const string CleanEditITunes = "clean-edit:itunes";
    public const string CleanEditDeezer = "clean-edit:deezer";

    // AI quality grading
    public const string AiGradingChat = "ai-grading:chat";
    public const string AiGradingJev = "ai-grading:jev";

    // External integrations
    public const string IntegrationDiscoverArchive = "integration:discover-archive";
    public const string IntegrationNavidrome = "integration:navidrome";
    public const string IntegrationSpotifyLikes = "integration:spotify-likes";

    public static string ForEnrichmentProvider(string providerName) => providerName switch
    {
        "AcoustID" => EnrichmentAcoustId,
        "MusicBrainzWeb" => EnrichmentMusicBrainz,
        "SpotifyAPI" => EnrichmentSpotify,
        "Deezer" => EnrichmentDeezer,
        "AppleMusic" => EnrichmentAppleMusic,
        "Tracker" => EnrichmentTracker,
        "YeTracker" => EnrichmentYeTracker,
        _ => $"enrichment:{providerName.ToLowerInvariant()}",
    };

    public static string ForTracklistProvider(EnrichmentProvider source) => source switch
    {
        EnrichmentProvider.MusicBrainzWeb => TracklistMusicBrainz,
        EnrichmentProvider.SpotifyAPI => TracklistSpotify,
        EnrichmentProvider.Deezer => TracklistDeezer,
        EnrichmentProvider.AppleMusic => TracklistAppleMusic,
        EnrichmentProvider.YeTracker => TracklistYeTracker,
        _ => $"tracklist:{source.ToString().ToLowerInvariant()}",
    };

    public static string ForDownloadProvider(string providerName) => providerName.ToLowerInvariant() switch
    {
        "spotiflac" => DownloadSpotiFlac,
        "slskd" => DownloadSlskd,
        "yt-dlp" => DownloadYtDlp,
        var other => $"download:{other}",
    };

    public static string ForUpgradeProvider(string providerName) => providerName.ToLowerInvariant() switch
    {
        "spotiflac" => UpgradeSpotiFlac,
        "slskd" => UpgradeSlskd,
        "yt-dlp" => UpgradeYtDlp,
        var other => $"upgrade:{other}",
    };
}
