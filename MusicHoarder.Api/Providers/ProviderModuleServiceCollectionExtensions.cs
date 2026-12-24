using Microsoft.Extensions.Options;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Composition;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Quality.Jev;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Providers;

/// <summary>
/// Registers all provider module implementations (lyrics, album covers, artist portraits),
/// their <see cref="IProviderDescriptor"/> metadata, and the central <see cref="IProviderRegistry"/>.
/// Adding a new provider requires registering its implementation and descriptor here; the registry,
/// runtime settings bridge, and Settings UI pick it up automatically.
/// </summary>
public static class ProviderModuleServiceCollectionExtensions
{
    public static IServiceCollection AddProviderModules(this IServiceCollection services)
    {
        // Lyrics provider modules + orchestrator
        services.AddSingleton<ILyricsProvider, LrcLibLyricsProvider>();
        services.AddSingleton<ILyricsProvider, AppleMusicLyricsProvider>();
        services.AddSingleton<ILyricsProvider, GeniusLyricsProvider>();
        services.AddSingleton<ILyricsFetcher, LyricsFetcher>();

        // Album cover provider modules + shared image downloader
        services.AddSingleton(sp =>
        {
            var imageHttpClient = SingletonHttpClientFactory.Create(
                timeout: TimeSpan.FromSeconds(60),
                userAgent: "MusicHoarder/1.0 (https://github.com/Jeffreyyvdb/MusicHoarder)");
            return ActivatorUtilities.CreateInstance<CoverImageDownloader>(sp, imageHttpClient);
        });
        services.AddSingleton<ICoverArtProvider, SpotifyCoverArtProvider>();
        services.AddSingleton<ICoverArtProvider, CoverArtArchiveCoverProvider>();
        services.AddSingleton<ICoverArtProvider, DeezerCoverArtProvider>();
        services.AddSingleton<ICoverArtProvider, AppleMusicCoverArtProvider>();

        // Artist portrait provider modules
        services.AddSingleton<IArtistImageProvider, SpotifyArtistImageProvider>();
        services.AddSingleton<IArtistImageProvider, DeezerArtistImageProvider>();

        // Provider descriptors across every capability category
        AddEnrichmentDescriptors(services);
        AddAlbumTracklistDescriptors(services);
        AddLyricsDescriptors(services);
        AddAlbumCoverDescriptors(services);
        AddArtistImageDescriptors(services);
        AddDownloadAndUpgradeDescriptors(services);
        AddMediaAndDiscoveryDescriptors(services);
        AddGradingAndIntegrationDescriptors(services);

        services.AddSingleton<IProviderRegistry, ProviderRegistry>();
        return services;
    }

    private static void AddEnrichmentDescriptors(IServiceCollection services)
    {
        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.EnrichmentAcoustId,
                ProviderCategory.Enrichment,
                "AcoustID",
                "Audio fingerprint lookup to MusicBrainz recordings.",
                () => 100,
                () => opts.CurrentValue.EnableAcoustIdProvider,
                supportsOrdering: true,
                checkReadiness: _ => Task.FromResult(
                    !string.IsNullOrWhiteSpace(opts.CurrentValue.AcoustIdApiKey)
                        ? ProviderReadiness.Ready
                        : ProviderReadiness.NotConfigured(
                            "Add your AcoustID API key in Keys and integrations.",
                            settingsTab: "instance",
                            settingsGroup: "acoustid")));
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.EnrichmentMusicBrainz,
                ProviderCategory.Enrichment,
                "MusicBrainz",
                "Open music encyclopedia (MBID, ISRC and artist + title search).",
                () => 200,
                () => opts.CurrentValue.EnableMusicBrainzWebProvider,
                supportsOrdering: true);
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            var creds = sp.GetRequiredService<ISpotifyAppCredentialsProvider>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.EnrichmentSpotify,
                ProviderCategory.Enrichment,
                "Spotify",
                "Spotify catalog matching (artist + title search and ISRC verification).",
                () => 300,
                () => opts.CurrentValue.EnableSpotifyApiProvider,
                supportsOrdering: true,
                checkReadiness: ct => CheckSpotifyCredsAsync(creds, ct));
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.EnrichmentDeezer,
                ProviderCategory.Enrichment,
                "Deezer",
                "Free catalog search with ISRC lookup.",
                () => 320,
                () => opts.CurrentValue.EnableDeezerProvider,
                supportsOrdering: true);
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.EnrichmentAppleMusic,
                ProviderCategory.Enrichment,
                "Apple Music",
                "Free iTunes Search API catalog matching.",
                () => 340,
                () => opts.CurrentValue.EnableAppleMusicProvider,
                supportsOrdering: true);
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.EnrichmentTracker,
                ProviderCategory.Enrichment,
                "Juice WRLD Tracker",
                "Community tracker catalog for unreleased and alternate Juice WRLD tracks.",
                () => 400,
                () => opts.CurrentValue.EnableTrackerProvider,
                supportsOrdering: true);
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.EnrichmentYeTracker,
                ProviderCategory.Enrichment,
                "Ye Tracker",
                "Local community tracker catalog for Kanye West unreleased tracks and eras.",
                () => 410,
                () => opts.CurrentValue.EnableYeTrackerProvider,
                supportsOrdering: true);
        });
    }

    private static void AddAlbumTracklistDescriptors(IServiceCollection services)
    {
        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.TracklistMusicBrainz,
                ProviderCategory.AlbumTracklist,
                "MusicBrainz",
                "Canonical release tracklists by MBID or album search.",
                () => 100,
                () => opts.CurrentValue.EnableCanonicalAlbumFetch && opts.CurrentValue.EnableMusicBrainzWebProvider,
                supportsOrdering: false);
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            var creds = sp.GetRequiredService<ISpotifyAppCredentialsProvider>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.TracklistSpotify,
                ProviderCategory.AlbumTracklist,
                "Spotify",
                "Official Spotify album tracklists.",
                () => 200,
                () => opts.CurrentValue.EnableCanonicalAlbumFetch && opts.CurrentValue.EnableSpotifyApiProvider,
                supportsOrdering: false,
                checkReadiness: ct => CheckSpotifyCredsAsync(creds, ct));
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.TracklistDeezer,
                ProviderCategory.AlbumTracklist,
                "Deezer",
                "Deezer album tracklists.",
                () => 300,
                () => opts.CurrentValue.EnableCanonicalAlbumFetch && opts.CurrentValue.EnableDeezerProvider,
                supportsOrdering: false);
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.TracklistAppleMusic,
                ProviderCategory.AlbumTracklist,
                "Apple Music",
                "iTunes / Apple Music album tracklists.",
                () => 400,
                () => opts.CurrentValue.EnableCanonicalAlbumFetch && opts.CurrentValue.EnableAppleMusicProvider,
                supportsOrdering: false);
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.TracklistYeTracker,
                ProviderCategory.AlbumTracklist,
                "Ye Tracker",
                "Community tracker album tracklists for unreleased Kanye West eras.",
                () => 500,
                () => opts.CurrentValue.EnableCanonicalAlbumFetch && opts.CurrentValue.EnableYeTrackerProvider,
                supportsOrdering: false);
        });
    }

    private static void AddLyricsDescriptors(IServiceCollection services)
    {
        services.AddSingleton<IProviderDescriptor>(_ => new ProviderModuleDescriptor(
            ProviderModuleIds.LyricsLrcLib,
            ProviderCategory.Lyrics,
            "LRCLIB",
            "Synced LRC, plain lyrics and instrumental detection.",
            () => 100,
            () => true,
            supportsOrdering: true));

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.LyricsAppleMusic,
                ProviderCategory.Lyrics,
                "Apple Music",
                "Synced and plain lyrics from Apple Music via the Paxsenix proxy (matched through iTunes).",
                () => 200,
                () => opts.CurrentValue.EnableAppleMusicLyrics,
                supportsOrdering: true);
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.LyricsGenius,
                ProviderCategory.Lyrics,
                "Genius",
                "Plain-text lyrics fallback when synced lyrics aren't available. Off by default: genius.com refuses most hosted servers.",
                () => 300,
                () => opts.CurrentValue.EnableGeniusLyrics,
                supportsOrdering: true);
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var trans = sp.GetRequiredService<IOptionsMonitor<LyricsTranscriptionOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.LyricsAiTranscription,
                ProviderCategory.Lyrics,
                "AI Transcription & Sync",
                "Whisper audio transcription, timing probes and LLM line alignment.",
                () => 400,
                () => trans.CurrentValue.Enabled,
                supportsOrdering: false,
                checkReadiness: _ => Task.FromResult(
                    trans.CurrentValue.HasCredentials
                        ? ProviderReadiness.Ready
                        : ProviderReadiness.NotConfigured(
                            "Add your Whisper API key and endpoint URL in Keys and integrations.",
                            settingsTab: "instance",
                            settingsGroup: "lyrics")));
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var trans = sp.GetRequiredService<IOptionsMonitor<LyricsTranscriptionOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.LyricsGeminiTranscription,
                ProviderCategory.Lyrics,
                "Gemini Transcribe",
                "Writes out songs that have no official lyrics, in place of Whisper. Needs AI Transcription & Sync, which takes over when Gemini is busy. Billed by Google.",
                () => 450,
                () => true,
                supportsOrdering: false,
                checkReadiness: _ =>
                {
                    // Transcription never starts without the Whisper credentials, a Gemini key or not.
                    var opts = trans.CurrentValue;
                    var missing = string.IsNullOrWhiteSpace(opts.GeminiApiKey)
                        ? "Add your Gemini API key in Keys and integrations."
                        : opts.HasCredentials
                            ? null
                            : "Add your Whisper API key and endpoint URL in Keys and integrations. Gemini does not run without them.";
                    return Task.FromResult(missing is null
                        ? ProviderReadiness.Ready
                        : ProviderReadiness.NotConfigured(missing, settingsTab: "instance", settingsGroup: "lyrics"));
                });
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var trans = sp.GetRequiredService<IOptionsMonitor<LyricsTranslationOptions>>();
            var grading = sp.GetRequiredService<IOptionsMonitor<QualityGradingOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.LyricsAiTranslation,
                ProviderCategory.Lyrics,
                "AI Translation & Romanization",
                "On-demand pronunciation guides and English translations for non-English lyrics.",
                () => 500,
                () => trans.CurrentValue.Enabled,
                supportsOrdering: false,
                checkReadiness: _ => Task.FromResult(
                    grading.CurrentValue.HasCredentials && !string.IsNullOrWhiteSpace(trans.CurrentValue.Model)
                        ? ProviderReadiness.Ready
                        : !grading.CurrentValue.HasCredentials
                            ? ProviderReadiness.NotConfigured(
                                "Add your AI grading API key and endpoint URL in Keys and integrations.",
                                settingsTab: "instance",
                                settingsGroup: "ai-grading")
                            : ProviderReadiness.NotConfigured(
                                "Set a translation model in Keys and integrations.",
                                settingsTab: "instance",
                                settingsGroup: "lyrics")));
        });
    }

    private static void AddAlbumCoverDescriptors(IServiceCollection services)
    {
        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            var creds = sp.GetRequiredService<ISpotifyAppCredentialsProvider>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.CoverSpotify,
                ProviderCategory.AlbumCover,
                "Spotify",
                "Official album art by matched track/album id or verified album search.",
                () => 100,
                () => opts.CurrentValue.EnableExternalCoverArtFetch && opts.CurrentValue.EnableSpotifyCovers,
                supportsOrdering: true,
                checkReadiness: ct => CheckSpotifyCredsAsync(creds, ct));
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.CoverArtArchive,
                ProviderCategory.AlbumCover,
                "Cover Art Archive",
                "Front cover images keyed by MusicBrainz release or release-group MBID.",
                () => 200,
                () => opts.CurrentValue.EnableExternalCoverArtFetch && opts.CurrentValue.EnableCoverArtArchiveCovers,
                supportsOrdering: true);
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.CoverDeezer,
                ProviderCategory.AlbumCover,
                "Deezer",
                "High-resolution album covers via verified Deezer album search.",
                () => 300,
                () => opts.CurrentValue.EnableExternalCoverArtFetch && opts.CurrentValue.EnableDeezerCovers,
                supportsOrdering: true);
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.CoverAppleMusic,
                ProviderCategory.AlbumCover,
                "Apple Music",
                "High-resolution iTunes artwork (upgraded to 3000×3000).",
                () => 400,
                () => opts.CurrentValue.EnableExternalCoverArtFetch && opts.CurrentValue.EnableAppleMusicCovers,
                supportsOrdering: true);
        });
    }

    private static void AddArtistImageDescriptors(IServiceCollection services)
    {
        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            var creds = sp.GetRequiredService<ISpotifyAppCredentialsProvider>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.ArtistImageSpotify,
                ProviderCategory.ArtistImage,
                "Spotify",
                "Official artist portraits from Spotify's catalog.",
                () => 100,
                () => opts.CurrentValue.EnableArtistImages,
                supportsOrdering: true,
                checkReadiness: ct => CheckSpotifyCredsAsync(creds, ct));
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.ArtistImageDeezer,
                ProviderCategory.ArtistImage,
                "Deezer",
                "Free artist portraits from Deezer.",
                () => 200,
                () => opts.CurrentValue.EnableArtistImages,
                supportsOrdering: true);
        });
    }

    private static void AddDownloadAndUpgradeDescriptors(IServiceCollection services)
    {
        // Song downloads
        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            var flac = sp.GetRequiredService<IOptionsMonitor<StreamingFlacOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.DownloadSpotiFlac,
                ProviderCategory.Download,
                "SpotiFLAC",
                "True-lossless FLAC via your streaming-flac acquisition sidecar.",
                () => DownloadChainPriority(opts.CurrentValue, "spotiflac", 100),
                () => IsInDownloadChain(opts.CurrentValue, "spotiflac") && flac.CurrentValue.Enabled,
                supportsOrdering: true,
                checkReadiness: _ => Task.FromResult(
                    flac.CurrentValue.HasEndpoint
                        ? ProviderReadiness.Ready
                        : ProviderReadiness.NotConfigured("Set StreamingFlac:SidecarUrl on the server.")));
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            var slskd = sp.GetRequiredService<IOptionsMonitor<SlskdOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.DownloadSlskd,
                ProviderCategory.Download,
                "Soulseek (slskd)",
                "Peer-to-peer FLAC and high-bitrate audio via your slskd instance.",
                () => DownloadChainPriority(opts.CurrentValue, "slskd", 200),
                () => IsInDownloadChain(opts.CurrentValue, "slskd") && slskd.CurrentValue.Enabled,
                supportsOrdering: true,
                checkReadiness: _ => Task.FromResult(
                    slskd.CurrentValue.HasConnection
                        ? ProviderReadiness.Ready
                        : ProviderReadiness.NotConfigured("Set Slskd:BaseUrl, ApiKey and DownloadsDirectory on the server.")));
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.DownloadYtDlp,
                ProviderCategory.Download,
                "YouTube (yt-dlp)",
                "Audio downloads from YouTube via yt-dlp.",
                () => DownloadChainPriority(opts.CurrentValue, "yt-dlp", 300),
                () => IsInDownloadChain(opts.CurrentValue, "yt-dlp"),
                supportsOrdering: true,
                checkReadiness: _ => Task.FromResult(
                    opts.CurrentValue.EnableWishlistDownloads
                        ? ProviderReadiness.Ready
                        : ProviderReadiness.NotConfigured("Wishlist downloads are off on this server (MusicEnricher:EnableWishlistDownloads).")));
        });

        // Quality upgrades
        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            var flac = sp.GetRequiredService<IOptionsMonitor<StreamingFlacOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.UpgradeSpotiFlac,
                ProviderCategory.QualityUpgrade,
                "SpotiFLAC",
                "Upgrades lossy tracks with a streaming identity to lossless FLAC.",
                () => DownloadChainPriority(opts.CurrentValue, "spotiflac", 100),
                () => IsInDownloadChain(opts.CurrentValue, "spotiflac") && flac.CurrentValue.Enabled,
                supportsOrdering: true,
                checkReadiness: _ => Task.FromResult(
                    flac.CurrentValue.HasEndpoint
                        ? ProviderReadiness.Ready
                        : ProviderReadiness.NotConfigured("Set StreamingFlac:SidecarUrl on the server.")));
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            var slskd = sp.GetRequiredService<IOptionsMonitor<SlskdOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.UpgradeSlskd,
                ProviderCategory.QualityUpgrade,
                "Soulseek (slskd)",
                "Searches Soulseek peers for strictly higher-bitrate or lossless replacements.",
                () => DownloadChainPriority(opts.CurrentValue, "slskd", 200),
                () => IsInDownloadChain(opts.CurrentValue, "slskd") && slskd.CurrentValue.Enabled,
                supportsOrdering: true,
                checkReadiness: _ => Task.FromResult(
                    slskd.CurrentValue.HasConnection
                        ? ProviderReadiness.Ready
                        : ProviderReadiness.NotConfigured("Set Slskd:BaseUrl, ApiKey and DownloadsDirectory on the server.")));
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.UpgradeYtDlp,
                ProviderCategory.QualityUpgrade,
                "YouTube (yt-dlp)",
                "Replaces lossy clean edits with the explicit original. It never improves quality.",
                () => DownloadChainPriority(opts.CurrentValue, "yt-dlp", 300),
                () => IsInDownloadChain(opts.CurrentValue, "yt-dlp"),
                supportsOrdering: true,
                checkReadiness: _ => Task.FromResult(
                    opts.CurrentValue.EnableWishlistDownloads
                        ? ProviderReadiness.Ready
                        : ProviderReadiness.NotConfigured("Wishlist downloads are off on this server (MusicEnricher:EnableWishlistDownloads).")));
        });
    }

    private static void AddMediaAndDiscoveryDescriptors(IServiceCollection services)
    {
        services.AddSingleton<IProviderDescriptor>(_ => new ProviderModuleDescriptor(
            ProviderModuleIds.MusicVideoYouTube,
            ProviderCategory.MusicVideo,
            "YouTube (yt-dlp)",
            "Searches, probes and downloads music videos played behind Now Playing.",
            () => 100,
            () => true,
            supportsOrdering: false));

        services.AddSingleton<IProviderDescriptor>(_ => new ProviderModuleDescriptor(
            ProviderModuleIds.CatalogDeezer,
            ProviderCategory.Catalog,
            "Deezer",
            "Command-palette track search and 30-second audio clips.",
            () => 100,
            () => true,
            supportsOrdering: false));

        services.AddSingleton<IProviderDescriptor>(_ => new ProviderModuleDescriptor(
            ProviderModuleIds.CatalogYouTube,
            ProviderCategory.Catalog,
            "YouTube (yt-dlp)",
            "Full-song audition streams proxied from YouTube inside the command palette.",
            () => 200,
            () => true,
            supportsOrdering: false));

        services.AddSingleton<IProviderDescriptor>(_ => new ProviderModuleDescriptor(
            ProviderModuleIds.ArtistDiscographyDeezer,
            ProviderCategory.ArtistDiscography,
            "Deezer",
            "Artist discographies on artist pages and new-release monitoring for followed artists.",
            () => 100,
            () => true,
            supportsOrdering: false));

        services.AddSingleton<IProviderDescriptor>(_ => new ProviderModuleDescriptor(
            ProviderModuleIds.CleanEditITunes,
            ProviderCategory.CleanEditReference,
            "Apple Music (iTunes)",
            "Explicit and clean edition 30-second previews from the iTunes Search API.",
            () => 100,
            () => true,
            supportsOrdering: false));

        services.AddSingleton<IProviderDescriptor>(_ => new ProviderModuleDescriptor(
            ProviderModuleIds.CleanEditDeezer,
            ProviderCategory.CleanEditReference,
            "Deezer",
            "Explicit and clean edition 30-second previews from Deezer.",
            () => 200,
            () => true,
            supportsOrdering: false));
    }

    private static void AddGradingAndIntegrationDescriptors(IServiceCollection services)
    {
        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var grading = sp.GetRequiredService<IOptionsMonitor<QualityGradingOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.AiGradingChat,
                ProviderCategory.AiGrading,
                "AI Chat Grader",
                "Grades enriched songs and canonical albums via your OpenAI-compatible / OpenRouter endpoint.",
                () => 100,
                () => grading.CurrentValue.Enabled,
                supportsOrdering: false,
                checkReadiness: _ => Task.FromResult(
                    grading.CurrentValue.HasCredentials
                        ? ProviderReadiness.Ready
                        : ProviderReadiness.NotConfigured(
                            "Add your AI grading API key and endpoint URL in Keys and integrations.",
                            settingsTab: "instance",
                            settingsGroup: "ai-grading")));
        });

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var jev = sp.GetRequiredService<IOptionsMonitor<JevGradingOptions>>();
            var grading = sp.GetRequiredService<IOptionsMonitor<QualityGradingOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.AiGradingJev,
                ProviderCategory.AiGrading,
                "Jev Decision Trial",
                "Shadow decision-model grader on OpenRouter's Decisions API.",
                () => 200,
                () => jev.CurrentValue.Enabled,
                supportsOrdering: false,
                checkReadiness: _ => Task.FromResult(
                    OpenRouterDecisionsClient.HasTrialCredentials(jev.CurrentValue, grading.CurrentValue)
                        ? ProviderReadiness.Ready
                        : ProviderReadiness.NotConfigured(
                            "Add your AI grading API key in Keys and integrations and configure JevGrading:Models on the server.",
                            settingsTab: "instance",
                            settingsGroup: "ai-grading")));
        });

        services.AddSingleton<IProviderDescriptor>(_ => new ProviderModuleDescriptor(
            ProviderModuleIds.IntegrationDiscoverArchive,
            ProviderCategory.Integrations,
            "Spotify Playlist Archive",
            "Daily snapshots of editorial Spotify playlists for Discover and playlist subscriptions.",
            () => 100,
            () => true,
            supportsOrdering: false));

        services.AddSingleton<IProviderDescriptor>(sp =>
        {
            var navidrome = sp.GetRequiredService<IOptionsMonitor<NavidromeOptions>>();
            return new ProviderModuleDescriptor(
                ProviderModuleIds.IntegrationNavidrome,
                ProviderCategory.Integrations,
                "Navidrome",
                "Two-way song like/star sync over Navidrome's Subsonic API.",
                () => 200,
                () => navidrome.CurrentValue.Enabled,
                supportsOrdering: false,
                checkReadiness: _ => Task.FromResult(
                    navidrome.CurrentValue.HasConnection
                        ? ProviderReadiness.Ready
                        : ProviderReadiness.NotConfigured(
                            "Add your Navidrome server URL, username, and password in Keys and integrations.",
                            settingsTab: "instance",
                            settingsGroup: "navidrome")));
        });

        services.AddSingleton<IProviderDescriptor>(_ => new ProviderModuleDescriptor(
            ProviderModuleIds.IntegrationSpotifyLikes,
            ProviderCategory.Integrations,
            "Save likes to Spotify",
            "Saves songs liked in MusicHoarder to your Spotify Liked Songs and removes them when you unlike them. Needs Spotify connected with the library permission.",
            () => 300,
            () => true,
            supportsOrdering: false));
    }

    private static async Task<ProviderReadiness> CheckSpotifyCredsAsync(
        ISpotifyAppCredentialsProvider creds, CancellationToken ct)
    {
        var (id, secret) = await creds.ResolveAsync(ct).ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(secret)
            ? ProviderReadiness.Ready
            : ProviderReadiness.NotConfigured(
                "Add your Spotify Client ID and Client Secret in Sources.",
                settingsTab: "sources");
    }

    private static bool IsInDownloadChain(MusicEnricherOptions opts, string name) =>
        DownloadProviderChain.Names(opts)
            .Any(n => string.Equals(n?.Trim(), name, StringComparison.OrdinalIgnoreCase));

    private static int DownloadChainPriority(MusicEnricherOptions opts, string name, int fallbackPriority)
    {
        var names = DownloadProviderChain.Names(opts);
        var idx = 0;
        foreach (var entry in names)
        {
            if (string.IsNullOrWhiteSpace(entry))
                continue;
            idx++;
            if (string.Equals(entry.Trim(), name, StringComparison.OrdinalIgnoreCase))
                return idx * 100;
        }
        return fallbackPriority + 1000;
    }
}
