using System.Diagnostics.Metrics;
using System.IO.Abstractions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.AppleMusic;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.Catalog;
using MusicHoarder.Api.CleanEdits;
using MusicHoarder.Api.CoverArtArchive;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Discover;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Download.Cookies;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Enrichment.AlbumTracklist;
using MusicHoarder.Api.Enrichment.AlbumTracklist.Providers;
using MusicHoarder.Api.Enrichment.Providers;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Navidrome;
using MusicHoarder.Api.Observability;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Pipeline;
using MusicHoarder.Api.Playback;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Chat;
using MusicHoarder.Api.Notifications;
using MusicHoarder.Api.Quality;
using MusicHoarder.Api.Quality.Jev;
using MusicHoarder.Api.Scanner;
using MusicHoarder.Api.Scrobbling;
using MusicHoarder.Api.Settings;
using MusicHoarder.Api.Settings.Instance;
using MusicHoarder.Api.Snapshots;
using MusicHoarder.Api.Soulseek;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.StreamingFlac;
using MusicHoarder.Api.Sync;
using MusicHoarder.Api.Version;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Composition;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Every options class, bound and validated as the app runs it. A method of its own so a test can
    /// run the real registrations against a test configuration.
    /// </summary>
    public static IServiceCollection AddMusicHoarderOptions(this IServiceCollection services)
    {
        services
            .AddOptions<MusicEnricherOptions>()
            .BindConfiguration(MusicEnricherOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MusicEnricherOptions>, MusicEnricherOptionsValidator>();

        services
            .AddOptions<FrontendOptions>()
            .BindConfiguration(FrontendOptions.SectionName);

        services
            .AddOptions<QualityGradingOptions>()
            .BindConfiguration(QualityGradingOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<QualityGradingOptions>, QualityGradingOptionsValidator>();
        services
            .AddOptions<JevGradingOptions>()
            .BindConfiguration(JevGradingOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services
            .AddOptions<LyricsTranscriptionOptions>()
            .BindConfiguration(LyricsTranscriptionOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services
            .AddOptions<LyricsTimingOptions>()
            .BindConfiguration(LyricsTimingOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services
            .AddOptions<LyricsTranslationOptions>()
            .BindConfiguration(LyricsTranslationOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services
            .AddOptions<SlskdOptions>()
            .BindConfiguration(SlskdOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services
            .AddOptions<StreamingFlacOptions>()
            .BindConfiguration(StreamingFlacOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<StreamingFlacOptions>, StreamingFlacOptionsValidator>();

        services
            .AddOptions<SyncOptions>()
            .BindConfiguration(SyncOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<SyncOptions>, SyncOptionsValidator>();

        services
            .AddOptions<NavidromeOptions>()
            .BindConfiguration(NavidromeOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<NavidromeOptions>, NavidromeOptionsValidator>();

        services
            .AddOptions<LastFmOptions>()
            .BindConfiguration(LastFmOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services
            .AddOptions<SpotifyOptions>()
            .BindConfiguration(SpotifyOptions.SectionName);

        services
            .AddOptions<AuthOptions>()
            .BindConfiguration(AuthOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services
            .AddOptions<ResendOptions>()
            .BindConfiguration(ResendOptions.SectionName);

        services
            .AddOptions<WebAuthnOptions>()
            .BindConfiguration(WebAuthnOptions.SectionName);

        return services;
    }

    public static IServiceCollection AddMusicHoarderServices(this IServiceCollection services)
    {
        services.AddMusicHoarderOptions();
        services.AddInstanceSettingsServices();

        services.AddHttpContextAccessor();
        services.AddScoped<HttpContextCurrentUserAccessor>();
        services.AddScoped<ICurrentUserAccessor>(sp => sp.GetRequiredService<HttpContextCurrentUserAccessor>());
        services.AddSingleton<IOwnerLookupService, OwnerLookupService>();
        services.AddBackgroundWork();
        services.AddSingleton<ISessionCookieService, SessionCookieService>();
        services.AddSingleton<IAuthService, AuthService>();
        services.AddScoped<AccountEraser>();
        services.AddSingleton<IAccountSwitchService, AccountSwitchService>();
        services.AddSingleton<ConsoleMagicLinkSender>();
        // Endpoint filters are not registered here: RequireCapabilityFilter is constructed with
        // its capability at map time, and RequireNonDemoFilter is activated by AddEndpointFilter<T>.
        // Both resolve ICurrentUserAccessor from RequestServices themselves.
        services.AddScoped<Sharing.ISharedLibraryGrantResolver, Sharing.SharedLibraryGrantResolver>();
        services.AddScoped<Sharing.ILibraryScopeResolver, Sharing.LibraryScopeResolver>();
        // What lets GET /songs and GET /api/albums answer 304. Scoped: it reads through the
        // request's own DbContext, as the caller the request resolved.
        services.AddScoped<ILibraryChangeStamp, LibraryChangeStamp>();
        services.AddSingleton<LibraryListBodyCache>();
        services.AddSingleton<OwnLibraryCache>();
        services.AddSingleton<SnapshotCache>();
        // Share-link open/play counter: holds the day's in-memory visitor salt and the per-share cap.
        services.AddSingleton<Sharing.ShareVisitTracker>();

        // Resend when an API key is set, the console fallback otherwise. The sender decides per send,
        // from the live options, so a key saved in Settings takes effect without a restart.
        services.AddSingleton<IMagicLinkSender>(sp => new ResendMagicLinkSender(
            SingletonHttpClientFactory.Create(timeout: TimeSpan.FromSeconds(10)),
            sp.GetRequiredService<IOptionsMonitor<ResendOptions>>(),
            sp.GetRequiredService<IOptionsMonitor<AuthOptions>>(),
            sp.GetRequiredService<ConsoleMagicLinkSender>(),
            sp.GetRequiredService<ILogger<ResendMagicLinkSender>>()));

        services.AddDataProtection()
            .SetApplicationName("MusicHoarder")
            .PersistKeysToFileSystem(ResolveDataProtectionKeysDirectory(
                Environment.GetEnvironmentVariable("Auth__DataProtectionKeysPath")
                ?? "/data/dpkeys"));
        services.AddSingleton<ISecretColumnProtector, SecretColumnProtector>();

        // FIDO2 relying-party config is derived from the frontend's public origin (which Aspire
        // injects) unless explicitly overridden in the WebAuthn section. Built lazily so the
        // frontend URL env var is populated by the time the first ceremony runs.
        services.AddSingleton<Fido2NetLib.IFido2>(sp =>
        {
            var webAuthn = sp.GetRequiredService<IOptionsMonitor<WebAuthnOptions>>().CurrentValue;
            var frontend = sp.GetRequiredService<IOptionsMonitor<FrontendOptions>>().CurrentValue;
            var (rpId, origins) = ResolveRelyingParty(webAuthn, frontend);
            return new Fido2NetLib.Fido2(new Fido2NetLib.Fido2Configuration
            {
                RPID = rpId,
                RPName = webAuthn.RpName,
                Origins = origins,
            });
        });
        services.AddSingleton<IWebAuthnService, WebAuthnService>();

        services.AddSingleton<JobManager>();
        services.AddSingleton<DirectoryAvailabilityMonitor>();
        services.AddSingleton<IDirectoryAvailability>(sp => sp.GetRequiredService<DirectoryAvailabilityMonitor>());
        services.AddHostedService(sp => sp.GetRequiredService<DirectoryAvailabilityMonitor>());

        // Background poll of the GitHub Releases API (ETag-cached) powering the in-app "update available"
        // banner. The named client carries the User-Agent GitHub requires; ServiceDefaults layers
        // resilience/telemetry onto factory clients automatically.
        services.AddHttpClient(ReleaseUpdateMonitor.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://api.github.com/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MusicHoarder-UpdateCheck");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            client.Timeout = TimeSpan.FromSeconds(15);
        });
        services.AddSingleton<ReleaseUpdateMonitor>();
        services.AddSingleton<IReleaseUpdateMonitor>(sp => sp.GetRequiredService<ReleaseUpdateMonitor>());
        services.AddHostedService(sp => sp.GetRequiredService<ReleaseUpdateMonitor>());
        services.AddSingleton<ScanProgressTracker>();
        services.AddSingleton<FingerprintProgressTracker>();
        services.AddSingleton<EnrichmentProgressTracker>();
        services.AddSingleton<LibraryBuilderProgressTracker>();
        services.AddSingleton<DownloadProgressTracker>();
        services.AddSingleton<Downloads.ZipDownloadConcurrencyGate>();
        services.AddSingleton<PurgeStatusTracker>();
        services.AddSingleton<IFpcalcService, FpcalcService>();
        services.AddSingleton<IAcoustIdMatchValidator, AcoustIdMatchValidator>();
        services.AddSingleton<IEnrichmentProvider, AcoustIdEnrichmentProvider>();
        services.AddSingleton<IEnrichmentProvider, MusicBrainzWebEnrichmentProvider>();
        services.AddSingleton<IEnrichmentProvider, SpotifyApiEnrichmentProvider>();
        services.AddSingleton<IEnrichmentProvider, DeezerEnrichmentProvider>();
        services.AddSingleton<IEnrichmentProvider, AppleMusicEnrichmentProvider>();
        services.AddSingleton<IEnrichmentProvider, TrackerEnrichmentProvider>();
        services.AddSingleton<YeTrackerCatalogService>();
        services.AddSingleton<IEnrichmentProvider, YeTrackerEnrichmentProvider>();
        services.AddSingleton<EnrichmentPipelineChannel>();
        // Pipeline-domain OTel metrics. Built after the channel so the queue-depth gauge can observe its
        // live in-flight count (one-way: the channel never depends on metrics).
        services.AddSingleton<PipelineMetrics>(sp =>
        {
            var metrics = new PipelineMetrics(sp.GetRequiredService<IMeterFactory>());
            var channel = sp.GetRequiredService<EnrichmentPipelineChannel>();
            metrics.SetQueueDepthProvider(() => channel.InFlight);
            return metrics;
        });
        services.AddProviderModules();
        services.AddSingleton<IRuntimeSettingsService, RuntimeSettingsService>();
        services.AddSingleton<IEnrichmentOrchestrator, EnrichmentOrchestrator>();
        services.AddSingleton<IDestinationPathResolver, DestinationPathResolver>();
        services.AddSingleton<IAlbumIdentityReconciler, AlbumIdentityReconciler>();
        services.AddScoped<IAlbumSplitHealer, AlbumSplitHealer>();
        services.AddScoped<IArtistCreditHealer, ArtistCreditHealer>();
        services.AddScoped<IArtistCreditRepairHealer, ArtistCreditRepairHealer>();
        services.AddScoped<IArtistDuplicateService, ArtistDuplicateService>();
        services.AddScoped<IAlbumDuplicateDetector, AlbumDuplicateDetector>();
        services.AddScoped<IInboxNameDetector, InboxNameDetector>();
        services.AddSingleton<InboxNameSuggestionRefresher>();
        services.AddHostedService(sp => sp.GetRequiredService<InboxNameSuggestionRefresher>());
        services.AddScoped<IDedupActionHistory, DedupActionHistoryService>();

        // History feed. Every source derives its entries from rows the pipeline already writes. The
        // endpoint fans sources out across isolated contexts from the scoped factory and merges/sorts
        // deterministically, so registration order is not load-bearing.
        services.AddScoped<Microsoft.EntityFrameworkCore.IDbContextFactory<MusicHoarderDbContext>, ScopedMusicHoarderDbContextFactory>();
        services.AddScoped<History.IActivitySource, History.Sources.LibraryWriteActivitySource>();
        services.AddScoped<History.IActivitySource, History.Sources.AcquisitionActivitySource>();
        services.AddScoped<History.IActivitySource, History.Sources.EnrichmentActivitySource>();
        services.AddScoped<History.IActivitySource, History.Sources.LyricsActivitySource>();
        services.AddScoped<History.IActivitySource, History.Sources.MusicVideoActivitySource>();
        services.AddScoped<History.IActivitySource, History.Sources.ArtworkActivitySource>();
        services.AddScoped<History.IActivitySource, History.Sources.ListeningActivitySource>();
        services.AddScoped<History.IActivitySource, History.Sources.SyncActivitySource>();
        services.AddScoped<History.IActivitySource, History.Sources.CurationActivitySource>();
        services.AddScoped<History.IActivitySource, History.Sources.PipelineActivitySource>();
        services.AddScoped<History.IActivitySource, History.Sources.FollowedArtistActivitySource>();
        services.AddSingleton<ICanonicalAlbumConsolidator, CanonicalAlbumConsolidator>();
        services.AddSingleton<IFingerprintSimilarityGate, FingerprintSimilarityGate>();
        services.AddSingleton<DuplicateCandidateGenerator>();
        services.AddSingleton<DuplicatePairConfirmer>();
        services.AddSingleton<IDuplicateDetectionService, DuplicateDetectionService>();
        services.AddSingleton<IEmbeddedPictureReader, TagLibEmbeddedPictureReader>();
        services.AddScoped<ICoverArtResolver, CoverArtResolver>();
        // In-memory index of resolved covers, so warm cover requests skip the filesystem scan and
        // TagLib read (see GetSongCover's fast path).
        services.AddSingleton<ICoverResolutionCache, CoverResolutionCache>();
        services.AddScoped<IArtistImageService, ArtistImageService>();
        services.AddSingleton<LibraryArtistNameCache>();
        services.AddScoped<ICallerArtistNames, CallerArtistNames>();
        // Portrait prefetch: the in-memory known-artist set, the request→worker queue, and the
        // worker that drains it (live provider lookups never happen on the HTTP request path).
        services.AddSingleton<IKnownArtistIndex, KnownArtistIndex>();
        services.AddSingleton<IArtistImagePrefetcher, ArtistImagePrefetcher>();
        services.AddHostedService<ArtistImagePrefetchBackgroundService>();
        services.AddScoped<IAlbumCoverWriter, AlbumCoverWriter>();

        // Disposable on-disk cache of resized WebP cover thumbnails (derived, regenerable artifacts).
        services.AddSingleton<ICoverThumbnailService>(sp =>
        {
            var dir = ResolveWritableDirectory(
                Environment.GetEnvironmentVariable("Artwork__CoverCacheDir") ?? "/data/cover-thumbs",
                "cover-thumbs",
                disposable: true);
            return new CoverThumbnailService(dir.FullName, sp.GetRequiredService<ILogger<CoverThumbnailService>>());
        });
        // Persistent on-disk storage for user-uploaded custom playlist covers.
        services.AddSingleton<Playlists.IPlaylistCoverStore>(sp =>
        {
            var dir = ResolveWritableDirectory(
                Environment.GetEnvironmentVariable("Artwork__PlaylistCoversDir") ?? "/data/playlist-covers",
                "playlist-covers");
            return new Playlists.PlaylistCoverStore(dir.FullName, sp.GetRequiredService<ILogger<Playlists.PlaylistCoverStore>>());
        });
        // Decodes a song to PCM for clients that cannot play the file as it is (?format=wav on the
        // stream endpoints), through a disposable on-disk cache of decoded songs.
        services.AddSingleton<IPcmSource, FfmpegPcmDecoder>();
        services.AddSingleton<CachedPcmDecoder>();
        services.AddSingleton<IPcmDecoder>(sp => sp.GetRequiredService<CachedPcmDecoder>());
        services.AddHostedService(sp => sp.GetRequiredService<CachedPcmDecoder>());
        // Bounded on-disk cache of lossy transcoded streams (?format=aac|opus|mp3&bitrate=...).
        services.AddSingleton<ITranscodeCacheService>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<MusicEnricherOptions>>();
            var configured = Environment.GetEnvironmentVariable("Audio__TranscodeCacheDir");
            var preferred = opts.Value.TranscodeCacheDir.TrimToNull()
                ?? configured.TrimToNull()
                ?? "/data/transcode-cache";
            var dir = ResolveWritableDirectory(preferred, "transcode-cache", disposable: true);
            return new TranscodeCacheService(
                dir.FullName,
                opts,
                sp.GetRequiredService<ILogger<TranscodeCacheService>>());
        });
        services.AddScoped<ILibraryTagWriter, TagLibLibraryTagWriter>();
        services.AddScoped<ILibraryDestinationCleaner, LibraryDestinationCleaner>();
        services.AddScoped<LibraryBuilderService>();
        services.AddScoped<HostedLibraryBuilder>();
        // Hosted storage builds a song by registering its file as an asset; folder mode copies and tags.
        services.AddScoped<ILibraryBuilderService>(sp =>
            sp.GetRequiredService<IOptions<MusicEnricherOptions>>().Value.StorageMode == StorageMode.Hosted
                ? sp.GetRequiredService<HostedLibraryBuilder>()
                : sp.GetRequiredService<LibraryBuilderService>());
        services.AddSingleton<Assets.AudioAssetRegistry>();
        services.AddScoped<Assets.UnusedFiles>();
        services.AddScoped<IPipelinePurgeService, PipelinePurgeService>();

        // Demo seeder runs first so its data is in place before background workers (which are
        // idempotent — synthetic rows are skipped anyway).
        services.AddHostedService<DemoSeederHostedService>();
        services.AddHostedService<ScannerBackgroundService>();
        services.AddHostedService<AutoScanBackgroundService>();
        services.AddHostedService<FingerprintBackgroundService>();
        services.AddHostedService<EnrichmentBackgroundService>();
        services.AddHostedService<LibraryBuilderBackgroundService>();

        // Wishlist downloader: fetches Pending wishlist items into the source tree, then the scanner
        // ingests them like any other file. Ordered provider chain (MusicEnricher:DownloadProviders);
        // an unconfigured slskd reports NotFound so the chain falls through to yt-dlp.
        services.AddSingleton<ISlskdClient>(sp => new SlskdClient(
            SingletonHttpClientFactory.Create(timeout: TimeSpan.FromSeconds(30)),
            sp.GetRequiredService<IOptionsMonitor<SlskdOptions>>(),
            sp.GetRequiredService<ILogger<SlskdClient>>()));
        services.AddSingleton<SlskdFileFetcher>();
        // Optional streaming-FLAC acquisition sidecar (spotiflac). Off unless StreamingFlac:SidecarUrl
        // is set — the provider then reports NotFound so the chain falls through. Infinite client
        // timeout: an /acquire call can take minutes, so the per-call linked CTS owns the deadline.
        services.AddSingleton<StreamingFlacSidecarClient>(sp => new StreamingFlacSidecarClient(
            SingletonHttpClientFactory.Create(timeout: Timeout.InfiniteTimeSpan),
            sp.GetRequiredService<IOptionsMonitor<StreamingFlacOptions>>(),
            sp.GetRequiredService<ILogger<StreamingFlacSidecarClient>>()));
        // yt-dlp stays first: ResolveProviders falls back to the first registered provider when the
        // configured chain resolves to nothing, and that fallback has always been yt-dlp. Each
        // provider registers its single instance under BOTH interfaces so the download chain and the
        // upgrade chain share one object. yt-dlp comes last among the upgrade providers for the same
        // fallback: its audio is lossy, so it only replaces clean edits.
        services.AddSingleton<IYtDlpCookieJar, YtDlpCookieJar>();
        // The check sends exactly the cookies it was given: a pooled handler's CookieContainer would
        // add what YouTube set on an earlier check, for an earlier jar.
        services.AddHttpClient(YouTubeCookieChecker.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false });
        services.AddSingleton<IYouTubeCookieChecker, YouTubeCookieChecker>();
        services.AddSingleton<YouTubeCookieService>();
        services.AddSingleton<YtDlpDownloadProvider>();
        services.AddSingleton<IDownloadProvider>(sp => sp.GetRequiredService<YtDlpDownloadProvider>());
        services.AddSingleton<SlskdDownloadProvider>();
        services.AddSingleton<IDownloadProvider>(sp => sp.GetRequiredService<SlskdDownloadProvider>());
        services.AddSingleton<IUpgradeProvider>(sp => sp.GetRequiredService<SlskdDownloadProvider>());
        services.AddSingleton<StreamingFlacDownloadProvider>();
        services.AddSingleton<IDownloadProvider>(sp => sp.GetRequiredService<StreamingFlacDownloadProvider>());
        services.AddSingleton<IUpgradeProvider>(sp => sp.GetRequiredService<StreamingFlacDownloadProvider>());
        services.AddSingleton<IUpgradeProvider>(sp => sp.GetRequiredService<YtDlpDownloadProvider>());
        // Cover art for freshly-downloaded files (the wishlist item's Spotify album image / YouTube
        // thumbnail) — plain image-CDN downloads, so no base address or per-provider throttle.
        services.AddSingleton<IDownloadArtworkEmbedder>(sp =>
        {
            var client = SingletonHttpClientFactory.Create(
                timeout: TimeSpan.FromSeconds(60),
                allowAutoRedirect: false,
                userAgent: "MusicHoarder/1.0 (https://github.com/Jeffreyyvdb/MusicHoarder)");
            return new DownloadArtworkEmbedder(
                client,
                sp.GetRequiredService<IOptions<MusicEnricherOptions>>(),
                sp.GetRequiredService<ILogger<DownloadArtworkEmbedder>>());
        });
        services.AddScoped<DownloadedSongRows>();
        services.AddScoped<StoredTrackReuse>();
        services.AddScoped<RequestedTrackIdentity>();
        services.AddScoped<WishlistDownloadProcessor>();
        services.AddHostedService<DownloadBackgroundService>();
        // Music videos ("clips"): companion YouTube fetch + audio↔video sync alignment worker.
        // Independent of the download provider chain so slskd/spotiflac audio still gets a clip.
        services.AddSingleton<IMusicVideoProbe, MusicVideoProbe>();
        services.AddSingleton<IMusicVideoFileAnalyzer, MusicVideoFileAnalyzer>();
        services.AddSingleton<IMusicVideoDownloader, MusicVideoDownloader>();
        services.AddSingleton<MusicVideoChannel>();
        services.AddSingleton<IFreeDiskSpace, DriveFreeDiskSpace>();
        services.AddScoped<MusicVideoAlignmentService>();
        services.AddHostedService<MusicVideoBackgroundService>();
        // Remembered "Choose video…" candidates, searched ahead of time for newly added songs.
        services.AddScoped<MusicVideoCandidateCache>();
        services.AddScoped<MusicVideoCandidatePrefetch>();
        services.AddHostedService<MusicVideoCandidatePrefetchService>();
        // Album completion: queues the tracks missing from albums the owner already holds part of, as
        // ordinary (lower-priority) wishlist items. Its own slow loop, so the throttle stays predictable.
        // The identity resolver stamps each queued track with its Spotify id — without one the lossless
        // provider can't acquire it and the whole fill degrades to the yt-dlp floor.
        services.AddScoped<IAlbumCompletionIdentityResolver, SpotifyAlbumCompletionIdentityResolver>();
        services.AddScoped<AlbumCompletionSweep>();
        services.AddHostedService<AlbumCompletionBackgroundService>();

        // Artist discographies, "Get album", and following artists for their new releases.
        services.AddScoped<Artists.ArtistCatalogResolver>();
        services.AddScoped<Artists.ArtistReleaseQueuer>();
        services.AddScoped<Artists.ArtistDiscographyService>();
        services.AddScoped<Library.SongReportService>();
        services.AddScoped<Library.ReplacedSongState>();
        services.AddScoped<Artists.IArtistReleaseNotifier, Artists.ArtistReleaseNotifier>();
        services.AddScoped<Artists.ArtistMonitorSweep>();
        services.AddHostedService<Artists.ArtistMonitorBackgroundService>();
        // Staged-source release: deletes a download's staged copy once its library copy is verified,
        // so downloads stop being stored twice. Own tracker (not a JobType) so the hourly sweep never
        // opens ingest runs; the purge service cancels it before deleting destination files.
        services.AddSingleton<TagLibAudioFileProbe>();
        services.AddSingleton<FfprobeAudioFileProbe>();
        services.AddSingleton<IAudioFileProbe>(sp => new FallbackAudioFileProbe(
            sp.GetRequiredService<TagLibAudioFileProbe>(),
            sp.GetRequiredService<FfprobeAudioFileProbe>(),
            sp.GetRequiredService<ILogger<FallbackAudioFileProbe>>()));
        services.AddSingleton<StagedSourceReleaseTracker>();
        services.AddScoped<StagedSourceReleaseService>();
        services.AddHostedService<StagedSourceReleaseBackgroundService>();
        // Audio assets: registers the files songs already have, in place. Off unless
        // MusicEnricher:EnableAudioAssetAdoption is set; it reads every file once.
        services.AddScoped<Assets.AudioAssetAdoptionService>();
        services.AddHostedService<Assets.AudioAssetAdoptionBackgroundService>();
        // Hosted storage only: the organized-tree manifest a backup host rebuilds the library from.
        services.AddScoped<Assets.LibraryManifestWriter>();
        services.AddHostedService<Assets.LibraryManifestBackgroundService>();
        // Storage usage: a background walk of every managed root, cached for the sidebar's storage bar
        // and its breakdown. The endpoints only read the store or ask it to refresh.
        services.AddScoped<Storage.StorageUsageCalculator>();
        services.AddSingleton<Storage.IStorageVolumeProbe, Storage.DriveInfoVolumeProbe>();
        services.AddSingleton<Storage.StorageUsageSnapshotStore>();
        services.AddHostedService<Storage.StorageUsageBackgroundService>();
        // Single-track URL import: resolves a pasted YouTube video's metadata via a yt-dlp probe.
        services.AddSingleton<Import.IYouTubeMetadataResolver, Import.YouTubeMetadataResolver>();
        // YouTube playlist wishlist sources: lists a playlist's videos via a flat yt-dlp read.
        services.AddSingleton<Import.IYouTubePlaylistReader, Import.YouTubePlaylistReader>();

        // Quality upgrades (manual + automatic): search/download worker over the IUpgradeProvider
        // chain, the merge sweep that swaps a verified better file into the target row (Id-preserving),
        // and the periodic auto-sweep that queues lossy library tracks.
        services.AddSingleton<QualityUpgradeChannel>();
        services.AddScoped<QualityUpgradeService>();
        services.AddScoped<UpgradeMergeService>();
        services.AddScoped<AutomaticUpgradeSweep>();
        services.AddScoped<ExplicitUpgradeSweep>();
        services.AddScoped<SharedUpgradeSweep>();
        services.AddHostedService<QualityUpgradeBackgroundService>();

        // Instance sync (receive side): ingest applies pushed tracks; the endpoint filter is the
        // machine-to-machine auth gate. Both are inert unless Sync:Mode=Receive.
        services.AddScoped<ISyncIngestService, SyncIngestService>();
        services.AddSingleton<SyncApiKeyFilter>();

        // Instance sync (push side): the builder's post-build hook feeds the channel; the worker
        // checks-then-uploads with a persistent outbox (TrackSyncState). Inert unless Sync:Mode=Push.
        services.AddSingleton<TrackSyncChannel>();
        services.AddSingleton<ITrackSyncEnqueuer, TrackSyncEnqueuer>();
        services.AddSingleton<ISyncPushClient>(sp => new SyncPushClient(
            SingletonHttpClientFactory.Create(timeout: Timeout.InfiniteTimeSpan), // per-call CTS owns timeouts (uploads are long)
            sp.GetRequiredService<IOptionsMonitor<SyncOptions>>(),
            sp.GetRequiredService<ILogger<SyncPushClient>>()));
        services.AddScoped<TrackSyncProcessor>();
        services.AddHostedService<TrackSyncBackgroundService>();

        // Two-way like/favorite sync with Navidrome (Subsonic star/unstar). Inert unless configured.
        // The Subsonic client uses an infinite HttpClient timeout; per-call CTS owns the deadline.
        services.AddSingleton<INavidromeClient>(sp => new NavidromeSubsonicClient(
            SingletonHttpClientFactory.Create(timeout: Timeout.InfiniteTimeSpan),
            sp.GetRequiredService<IOptionsMonitor<NavidromeOptions>>()));
        services.AddSingleton<NavidromeLikeSyncChannel>();
        services.AddSingleton<INavidromeLikeEnqueuer, NavidromeLikeEnqueuer>();
        services.AddScoped<NavidromeLikeReconciler>();
        services.AddHostedService<NavidromeLikeSyncBackgroundService>();

        // Per-user Last.fm and ListenBrainz scrobbling with durable PostgreSQL outbox.
        services.AddSingleton<ILastFmScrobbleClient>(sp => new LastFmScrobbleClient(
            SingletonHttpClientFactory.Create(timeout: TimeSpan.FromSeconds(15)),
            sp.GetRequiredService<IOptionsMonitor<LastFmOptions>>()));
        services.AddSingleton<IListenBrainzScrobbleClient>(_ => new ListenBrainzScrobbleClient(
            SingletonHttpClientFactory.Create(timeout: TimeSpan.FromSeconds(15), allowAutoRedirect: false)));
        services.AddSingleton<ScrobbleWakeSignal>();
        services.AddScoped<ScrobbleOutboxProcessor>();
        services.AddHostedService<ScrobbleDeliveryBackgroundService>();

        // Multi-provider canonical album tracklists (full-album view, missing tracks greyed out).
        services.AddSingleton<IAlbumTracklistProvider, MusicBrainzAlbumTracklistProvider>();
        services.AddSingleton<IAlbumTracklistProvider, SpotifyAlbumTracklistProvider>();
        services.AddSingleton<IAlbumTracklistProvider, DeezerAlbumTracklistProvider>();
        services.AddSingleton<IAlbumTracklistProvider, AppleMusicAlbumTracklistProvider>();
        services.AddSingleton<YeTrackerTracklistCatalogService>();
        services.AddSingleton<IAlbumTracklistProvider, YeTrackerAlbumTracklistProvider>();
        services.AddHostedService<CanonicalAlbumFetchService>();
        services.AddHostedService<LyricsTimingCheckService>();

        services.AddHostedService<ExternalCoverArtSweepBackgroundService>();
        services.AddHostedService<IngestRunMonitor>();
        // Per-owner pipeline-quality snapshots, captured when a run finalizes (see IngestRunMonitor /
        // QualityGradingBackgroundService). Scoped — it reads/writes through the request DB scope.
        services.AddScoped<IEnrichmentSnapshotService, EnrichmentSnapshotService>();

        // AI quality grading. The chat client + dossier factory are stateless singletons; the
        // grading service creates its own DB scopes so it works from the background sweep and the
        // request path alike.
        services.AddSingleton<QualityGradingProgressTracker>();
        services.AddSingleton<QualityGradingChannel>();
        services.AddSingleton<IQualityDossierFactory, QualityDossierFactory>();
        services.AddSingleton<IChatCompletionClient>(sp =>
        {
            var httpClient = SingletonHttpClientFactory.Create(timeout: Timeout.InfiniteTimeSpan);
            return new OpenAiCompatibleChatClient(
                httpClient,
                sp.GetRequiredService<IOptionsMonitor<QualityGradingOptions>>(),
                sp.GetRequiredService<ILogger<OpenAiCompatibleChatClient>>(),
                sp.GetRequiredService<IProviderRegistry>());
        });
        services.AddSingleton<IQualityGradingService, QualityGradingService>();
        services.AddHostedService<QualityGradingBackgroundService>();

        // The clean-edit check: compares built files with the free iTunes and Deezer previews of both
        // editions. Singletons, so the two catalogs' pacing is shared by every run.
        // Its own client, outside the factory's defaults: their resilience handler would retry a 429
        // against a throttled catalog, and the reference client keeps its own backoff. Pooled
        // connections still rotate, so DNS changes are picked up.
        services.AddSingleton<IEditionReferenceClient>(sp => new EditionReferenceClient(
            EditionReferenceClient.CreateHttpClient(),
            sp.GetRequiredService<IOptions<MusicEnricherOptions>>(),
            sp.GetRequiredService<ILogger<EditionReferenceClient>>(),
            deezerInterval: null,
            sp.GetRequiredService<IProviderRegistry>()));
        services.AddSingleton<IMonoDecoder, FfmpegMonoDecoder>();
        services.AddSingleton<CleanEditChecker>();
        services.AddSingleton<CleanEditSweep>();
        services.AddSingleton<IExplicitEditionVerifier, ExplicitEditionVerifier>();

        // Album reconciliation grading — shares the chat client + QualityGradingOptions above.
        services.AddSingleton<AlbumGradingProgressTracker>();
        services.AddSingleton<AlbumGradingChannel>();
        services.AddSingleton<IAlbumGradingDossierFactory, AlbumGradingDossierFactory>();
        services.AddSingleton<IAlbumGradingService, AlbumGradingService>();
        services.AddHostedService<AlbumGradingBackgroundService>();

        // The grader trial (Quality/Jev): decision models grade the same dossiers in shadow, into
        // GraderComparisonRuns only. Shares the QualityGrading OpenRouter key.
        services.AddSingleton<IDecisionClient>(sp => new OpenRouterDecisionsClient(
            SingletonHttpClientFactory.Create(timeout: Timeout.InfiniteTimeSpan),
            sp.GetRequiredService<IOptionsMonitor<JevGradingOptions>>(),
            sp.GetRequiredService<IOptionsMonitor<QualityGradingOptions>>(),
            sp.GetRequiredService<ILogger<OpenRouterDecisionsClient>>(),
            sp.GetRequiredService<IProviderRegistry>()));
        services.AddSingleton<IJevGradingService, JevGradingService>();
        services.AddSingleton<IGraderTrialRecorder, GraderTrialRecorder>();
        services.AddSingleton<GraderTrialRunner>();
        services.AddScoped<GraderTrialService>();
        services.AddHostedService<JevShadowGradingBackgroundService>();

        services.AddHealthChecks()
            .AddCheck<LibraryDirectoriesHealthCheck>("library-directories", tags: ["pipeline"])
            .AddCheck<SpotifyTokenRefreshHealthCheck>("spotify-token-refresh", tags: ["pipeline"]);

        services.AddScoped<IFileSystem, FileSystem>();
        services.AddScoped<IFileScanner, FileScanner>();
        services.AddScoped<IIndexService, IndexService>();

        services.AddSingleton<IAcoustIdService>(sp =>
        {
            var httpClient = SingletonHttpClientFactory.Create(
                baseAddress: new Uri("https://api.acoustid.org/"));
            var options = sp.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>();
            var logger = sp.GetRequiredService<ILogger<AcoustIdService>>();
            return new AcoustIdService(httpClient, options, logger);
        });

        services.AddSingleton<IMusicBrainzWebService>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<MusicEnricherOptions>>();
            var httpClient = SingletonHttpClientFactory.Create(
                timeout: TimeSpan.FromSeconds(30),
                baseAddress: new Uri("https://musicbrainz.org/ws/2/"),
                userAgent: options.Value.MusicBrainzUserAgent);
            var logger = sp.GetRequiredService<ILogger<MusicBrainzWebService>>();
            return new MusicBrainzWebService(httpClient, options, logger);
        });
        services.AddSingleton<MusicBrainzAlbumIndex>();

        services.AddSingleton<ITrackerCatalogService>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<MusicEnricherOptions>>();
            var baseUrl = options.Value.TrackerApiBaseUrl;
            if (!baseUrl.EndsWith('/'))
                baseUrl += "/";
            var httpClient = SingletonHttpClientFactory.Create(
                timeout: TimeSpan.FromSeconds(30),
                baseAddress: new Uri(baseUrl),
                userAgent: "MusicHoarder/1.0 (+https://github.com/Jeffreyyvdb/MusicHoarder)");
            var logger = sp.GetRequiredService<ILogger<JuiceWrldTrackerService>>();
            return new JuiceWrldTrackerService(httpClient, options, logger);
        });

        // Allow for search results, JSON escaping and Genius HTML while bounding buffered replies.
        const long maxLyricsResponseBytes = 8 * 1024 * 1024;
        services.AddSingleton<ILrcLibService>(sp =>
        {
            var httpClient = SingletonHttpClientFactory.Create(
                baseAddress: new Uri("https://lrclib.net/"),
                userAgent: "MusicHoarder/1.0 (https://github.com/Jeffreyyvdb/MusicHoarder)");
            httpClient.MaxResponseContentBufferSize = maxLyricsResponseBytes;
            var logger = sp.GetRequiredService<ILogger<LrcLibService>>();
            return new LrcLibService(httpClient, logger);
        });
        services.AddSingleton<ILrcLibEntryReader>(sp => (LrcLibService)sp.GetRequiredService<ILrcLibService>());

        services.AddSingleton<IGeniusLyricsService>(sp =>
        {
            var httpClient = SingletonHttpClientFactory.Create(
                timeout: TimeSpan.FromSeconds(15),
                baseAddress: new Uri("https://genius.com/"),
                userAgent: "MusicHoarder/1.0 (+https://github.com/Jeffreyyvdb/MusicHoarder)");
            httpClient.MaxResponseContentBufferSize = maxLyricsResponseBytes;
            return new GeniusLyricsService(
                httpClient,
                sp.GetRequiredService<IOptions<MusicEnricherOptions>>(),
                sp.GetRequiredService<ILogger<GeniusLyricsService>>(),
                sp.GetRequiredService<TimeProvider>());
        });

        services.AddSingleton<IAppleMusicLyricsService>(sp =>
        {
            var httpClient = SingletonHttpClientFactory.Create(
                timeout: TimeSpan.FromSeconds(20),
                baseAddress: new Uri("https://lyrics.paxsenix.org/"),
                userAgent: "MusicHoarder/1.0 (+https://github.com/Jeffreyyvdb/MusicHoarder)");
            httpClient.MaxResponseContentBufferSize = maxLyricsResponseBytes;
            return new AppleMusicLyricsService(
                httpClient,
                sp.GetRequiredService<IAppleMusicCatalogService>(),
                sp.GetRequiredService<IOptions<MusicEnricherOptions>>(),
                sp.GetRequiredService<ILogger<AppleMusicLyricsService>>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<AppleMusicAlbumIndex>());
        });

        // Experimental AI lyrics transcription (OpenAI-compatible /audio/transcriptions). Infinite
        // HttpClient timeout — the service bounds each call itself via LyricsTranscriptionOptions.TimeoutSeconds.
        // The aligner calls OpenRouter (same creds as QualityGrading) with its own fast LlmModel + reasoning off.
        // One limiter for the whole process: the provider's request-per-minute allowance is org-wide, so
        // the sweep, the probe and a user-triggered re-sync all have to queue behind the same counter.
        services.AddSingleton<LyricsTranscriptionRateLimiter>();
        services.AddSingleton<LlmLyricsAligner>(sp => new LlmLyricsAligner(
            SingletonHttpClientFactory.Create(timeout: Timeout.InfiniteTimeSpan),
            sp.GetRequiredService<IOptionsMonitor<QualityGradingOptions>>(),
            sp.GetRequiredService<IOptionsMonitor<LyricsTranscriptionOptions>>(),
            sp.GetRequiredService<ILogger<LlmLyricsAligner>>()));
        services.AddSingleton(sp => new GeminiTranscriptionClient(
            SingletonHttpClientFactory.Create(timeout: Timeout.InfiniteTimeSpan),
            sp.GetRequiredService<IOptionsMonitor<LyricsTranscriptionOptions>>(),
            sp.GetRequiredService<IProviderRegistry>(),
            sp.GetRequiredService<ILogger<GeminiTranscriptionClient>>()));
        services.AddSingleton<ILyricsTranscriptionService>(sp =>
        {
            var httpClient = SingletonHttpClientFactory.Create(timeout: Timeout.InfiniteTimeSpan);
            return new LyricsTranscriptionService(
                httpClient,
                sp.GetRequiredService<ILrcLibService>(),
                sp.GetRequiredService<LlmLyricsAligner>(),
                sp.GetRequiredService<LyricsTranscriptionRateLimiter>(),
                sp.GetRequiredService<IOptionsMonitor<LyricsTranscriptionOptions>>(),
                sp.GetRequiredService<IOptions<MusicEnricherOptions>>(),
                sp.GetRequiredService<ILogger<LyricsTranscriptionService>>(),
                sp.GetRequiredService<IProviderRegistry>(),
                sp.GetRequiredService<GeminiTranscriptionClient>());
        });

        // The transcription audio meter. A singleton on purpose: it is one allowance for every caller (the
        // sweeps and the AI lyrics button), and concurrent requests must see each other's spend.
        services.AddSingleton<TranscriptionAudioBudget>();
        services.AddSingleton<LyricsTimingProbe>();

        // On-demand lyrics pronunciation + translation. Same OpenRouter creds as QualityGrading with its
        // own cheap multilingual model; the service bounds each call via LyricsTranslationOptions.TimeoutSeconds.
        services.AddSingleton<ILyricsTranslationService>(sp => new LyricsTranslationService(
            SingletonHttpClientFactory.Create(timeout: Timeout.InfiniteTimeSpan),
            sp.GetRequiredService<IOptionsMonitor<QualityGradingOptions>>(),
            sp.GetRequiredService<IOptionsMonitor<LyricsTranslationOptions>>(),
            sp.GetRequiredService<ILogger<LyricsTranslationService>>(),
            sp.GetRequiredService<IProviderRegistry>()));

        services.AddSingleton<ISpotifyAppCredentialsProvider, SpotifyAppCredentialsProvider>();

        // The app-token transport (client-credentials token cache, rate limit, 429/401 policy) is
        // one singleton so every catalog lookup shares the token cache and the request budget.
        services.AddSingleton<SpotifyClientCredentialsClient>(sp =>
        {
            var httpClient = SingletonHttpClientFactory.Create(timeout: TimeSpan.FromSeconds(60));
            var cache = sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();
            var options = sp.GetRequiredService<IOptions<MusicEnricherOptions>>();
            var logger = sp.GetRequiredService<ILogger<SpotifyClientCredentialsClient>>();
            return new SpotifyClientCredentialsClient(httpClient, cache, options, logger, sp.GetRequiredService<TimeProvider>());
        });

        services.AddSingleton<ISpotifyCatalogSearchService>(sp => new SpotifyCatalogSearchService(
            sp.GetRequiredService<SpotifyClientCredentialsClient>(),
            sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(),
            sp.GetRequiredService<IOptions<MusicEnricherOptions>>()));

        services.AddSingleton<IDeezerCatalogService>(sp =>
        {
            var httpClient = SingletonHttpClientFactory.Create(timeout: TimeSpan.FromSeconds(60));
            var cache = sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();
            var options = sp.GetRequiredService<IOptions<MusicEnricherOptions>>();
            var logger = sp.GetRequiredService<ILogger<DeezerCatalogService>>();
            return new DeezerCatalogService(httpClient, cache, options, logger);
        });

        services.AddSingleton<ISpotifyPlaylistArchive>(sp =>
        {
            var httpClient = SingletonHttpClientFactory.Create(
                timeout: TimeSpan.FromSeconds(60),
                userAgent: "MusicHoarder");
            return new SpotifyPlaylistArchiveClient(
                httpClient,
                sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(),
                sp.GetRequiredService<IOptions<MusicEnricherOptions>>(),
                sp.GetRequiredService<ILogger<SpotifyPlaylistArchiveClient>>());
        });

        services.AddSingleton<IAppleMusicCatalogService>(sp =>
        {
            var httpClient = SingletonHttpClientFactory.Create(timeout: TimeSpan.FromSeconds(60));
            var cache = sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();
            var options = sp.GetRequiredService<IOptions<MusicEnricherOptions>>();
            var logger = sp.GetRequiredService<ILogger<AppleMusicCatalogService>>();
            return new AppleMusicCatalogService(httpClient, cache, options, logger);
        });
        services.AddSingleton<AppleMusicAlbumIndex>();

        services.AddSingleton<ICoverArtArchiveClient>(sp =>
        {
            var httpClient = SingletonHttpClientFactory.Create(timeout: TimeSpan.FromSeconds(60));
            var options = sp.GetRequiredService<IOptions<MusicEnricherOptions>>();
            var logger = sp.GetRequiredService<ILogger<CoverArtArchiveClient>>();
            return new CoverArtArchiveClient(httpClient, options, logger);
        });

        services.AddSingleton<IExternalCoverArtFetcher>(sp => new ExternalCoverArtFetcher(
            sp.GetServices<ICoverArtProvider>(),
            sp.GetRequiredService<ISpotifyAppCredentialsProvider>(),
            sp.GetRequiredService<IProviderRegistry>(),
            sp.GetRequiredService<ILogger<ExternalCoverArtFetcher>>()));

        services.AddSingleton<ISpotifyOAuthService>(sp =>
        {
            var httpClient = SingletonHttpClientFactory.Create();
            var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();
            var spotifyOpts = sp.GetRequiredService<IOptions<SpotifyOptions>>();
            var logger = sp.GetRequiredService<ILogger<SpotifyOAuthService>>();
            var ownerLookup = sp.GetRequiredService<IOwnerLookupService>();
            return new SpotifyOAuthService(scopeFactory, httpClient, ownerLookup, spotifyOpts, logger);
        });
        services.AddSingleton<SpotifyTokenRefreshHealth>();
        services.AddHostedService<SpotifyTokenRefreshService>();
        services.AddHostedService<SpotifyLibraryMatchBackgroundService>();
        services.AddSingleton<SpotifyLikeSweepGate>();
        services.AddScoped<SpotifyLikeMirrorReconciler>();
        services.AddSingleton<SpotifyLikeMirrorBackgroundService>();
        services.AddSingleton<ISpotifyLikeMirrorTrigger>(sp => sp.GetRequiredService<SpotifyLikeMirrorBackgroundService>());
        services.AddHostedService(sp => sp.GetRequiredService<SpotifyLikeMirrorBackgroundService>());
        services.AddSingleton<ISpotifyIsrcResolver, SpotifyIsrcResolver>();
        services.AddScoped<IWishlistService, WishlistService>();
        services.AddHostedService<WishlistSyncBackgroundService>();

        services.AddMemoryCache();
        services.AddSingleton<ISpotifyApiService>(sp =>
        {
            var httpClient = SingletonHttpClientFactory.Create();
            var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();
            var oauthService = sp.GetRequiredService<ISpotifyOAuthService>();
            var cache = sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();
            var logger = sp.GetRequiredService<ILogger<SpotifyApiService>>();
            var ownerLookup = sp.GetRequiredService<IOwnerLookupService>();
            var options = sp.GetRequiredService<IOptions<MusicEnricherOptions>>();
            return new SpotifyApiService(scopeFactory, oauthService, httpClient, cache, ownerLookup, options, logger);
        });
        services.AddSingleton<ISpotifyLibraryComparisonService>(sp =>
        {
            var spotifyApi = sp.GetRequiredService<ISpotifyApiService>();
            var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();
            var logger = sp.GetRequiredService<ILogger<SpotifyLibraryComparisonService>>();
            var ownerLookup = sp.GetRequiredService<IOwnerLookupService>();
            var navidromeLikeEnqueuer = sp.GetRequiredService<INavidromeLikeEnqueuer>();
            var trackSyncEnqueuer = sp.GetRequiredService<ITrackSyncEnqueuer>();
            var spotifyOptions = sp.GetRequiredService<IOptions<SpotifyOptions>>();
            return new SpotifyLibraryComparisonService(
                spotifyApi, scopeFactory, ownerLookup, navidromeLikeEnqueuer, trackSyncEnqueuer, spotifyOptions, logger);
        });

        // Playback sync ("Connect"): the live per-account session and device registry is an
        // in-memory singleton (the API runs as one replica); the flusher sweeps reachability and
        // writes changed sessions to PlaybackSessions in batches, plus once more at shutdown.
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IPlaybackSessionStore, EfPlaybackSessionStore>();
        services.AddSingleton<PlaybackCoordinator>();
        services.AddHostedService<PlaybackSessionFlushService>();

        // Chat between accounts, and the browser notifications that announce it. The hub (open
        // streams) and the push queue are in-memory singletons, like playback sync; the VAPID key
        // pair is generated and stored on first use unless WebPush:PublicKey/PrivateKey are set.
        services
            .AddOptions<WebPushOptions>()
            .BindConfiguration(WebPushOptions.SectionName);
        services.AddSingleton<IVapidKeyStore, VapidKeyStore>();
        services.AddSingleton<IWebPushSender, WebPushSender>();
        services.AddHttpClient(WebPushSender.HttpClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(15);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("MusicHoarder-WebPush");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        // The iPhone app is a web view without Web Push: it is reached through APNs, once the
        // operator configures a key (Apns:*). One dispatcher sends every notification both ways.
        services
            .AddOptions<ApnsOptions>()
            .BindConfiguration(ApnsOptions.SectionName)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<ApnsOptions>, ApnsOptionsValidator>();
        services.AddSingleton<IApnsSender, ApnsSender>();
        services.AddHttpClient(ApnsSender.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestVersion = System.Net.HttpVersion.Version20;
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;
        });
        services.AddSingleton<PushTestLimiter>();
        services.AddScoped<IPushDispatcher, PushDispatcher>();
        services.AddHttpClient(LinkPreviewService.HttpClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(10);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("MusicHoarder-LinkPreview");
            })
            // A Spotify short link is resolved by reading its redirect, never by following it.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<ILinkPreviewService, LinkPreviewService>();
        services.AddSingleton<ChatHub>();
        services.AddSingleton<ChatSendLimiter>();
        services.AddSingleton<ChatNotificationQueue>();
        services.AddSingleton<IChatNotificationQueue>(sp => sp.GetRequiredService<ChatNotificationQueue>());
        services.AddHostedService<ChatPushService>();
        services.AddScoped<ChatService>();

        // Export Spotify Liked Songs + playlists to on-disk .m3u8 files for Navidrome/Plex/Jellyfin.
        services.AddSingleton<IM3uPlaylistWriter, M3uPlaylistWriter>();
        services.AddSingleton<IM3uPlaylistParser, M3uPlaylistParser>();
        services.AddSingleton<Playlists.IM3uTrackMatcher, Playlists.M3uTrackMatcher>();
        services.AddScoped<Playlists.ListImporter>();
        services.AddScoped<IPlaylistExportService, PlaylistExportService>();
        services.AddHostedService<PlaylistExportBackgroundService>();
        services.AddHostedService<StoredGenreCleanupBackgroundService>();

        // MusicHoarder's own playlists: exported to the same folder shortly after each edit, and on an
        // interval for tracks built since.
        services.AddSingleton<Playlists.LibraryPlaylistExportQueue>();
        services.AddSingleton<Playlists.ILibraryPlaylistExporter, Playlists.LibraryPlaylistExporter>();
        services.AddHostedService<Playlists.LibraryPlaylistExportBackgroundService>();

        services.AddCatalog();

        return services;
    }

    /// <summary>
    /// Resolves the data-protection keys directory from <see cref="AuthOptions.DataProtectionKeysPath"/>,
    /// falling back to <c>~/.aspnet/DataProtection-Keys</c>-style local directory when the configured
    /// path isn't writable (e.g. when the volume mount hasn't been created yet on first dev boot).
    /// </summary>
    private static DirectoryInfo ResolveDataProtectionKeysDirectory(string configuredPath)
        => ResolveWritableDirectory(configuredPath, "dpkeys");

    /// <summary>
    /// Returns <paramref name="configuredPath"/> as a created directory, falling back to a local
    /// <c>&lt;BaseDirectory&gt;/&lt;fallbackName&gt;</c> when the configured path isn't writable (typical on
    /// first dev boot when the mount target doesn't exist yet). A <paramref name="disposable"/> cache
    /// may also land in the temp directory: a container running as <c>PUID</c> can write neither.
    /// </summary>
    internal static DirectoryInfo ResolveWritableDirectory(
        string configuredPath, string fallbackName, bool disposable = false, string? baseDirectory = null)
    {
        try
        {
            var dir = new DirectoryInfo(configuredPath);
            if (!dir.Exists)
                dir.Create();
            return dir;
        }
        catch
        {
            try
            {
                return Directory.CreateDirectory(Path.Combine(baseDirectory ?? AppContext.BaseDirectory, fallbackName));
            }
            catch (Exception ex) when (disposable && (ex is IOException or UnauthorizedAccessException))
            {
                return Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"musichoarder-{fallbackName}"));
            }
        }
    }

    /// <summary>
    /// Resolves the FIDO2 relying-party id (registrable domain) and allowed origins. Explicit
    /// <see cref="WebAuthnOptions"/> values win; otherwise both are derived from the frontend's
    /// public base URL (the browser origin). Falls back to localhost for a bare API boot.
    /// </summary>
    internal static (string RpId, HashSet<string> Origins) ResolveRelyingParty(
        WebAuthnOptions webAuthn, FrontendOptions frontend)
    {
        var origins = new HashSet<string>(webAuthn.Origins
            .Where(o => !string.IsNullOrWhiteSpace(o))
            .Select(o => o.TrimEnd('/')), StringComparer.OrdinalIgnoreCase);

        Uri? frontendUri = null;
        if (!string.IsNullOrWhiteSpace(frontend.PublicBaseUrl)
            && Uri.TryCreate(frontend.PublicBaseUrl, UriKind.Absolute, out var parsed))
        {
            frontendUri = parsed;
            origins.Add($"{parsed.Scheme}://{parsed.Authority}");
        }

        var rpId = !string.IsNullOrWhiteSpace(webAuthn.RpId)
            ? webAuthn.RpId
            : frontendUri?.Host ?? "localhost";

        // A credential is bound to the registrable domain, so it is equally valid on the apex and
        // its `www.` host — but Fido2 still checks the assertion's full origin against this
        // allow-list. For every configured/derived origin, add its apex⇄`www.` counterpart so a
        // browser hitting either host passes without extra config.
        foreach (var sibling in origins.SelectMany(WwwSiblingOrigins).ToList())
            origins.Add(sibling);

        if (origins.Count == 0)
            origins.Add("https://localhost");

        return (rpId, origins);
    }

    /// <summary>
    /// Yields the apex⇄<c>www.</c> counterpart of <paramref name="origin"/>: a host carrying a
    /// <c>www.</c> prefix maps to the bare apex and vice-versa. Single-label hosts (e.g.
    /// <c>localhost</c>) and IP literals are skipped — they have no meaningful <c>www.</c> sibling.
    /// </summary>
    private static IEnumerable<string> WwwSiblingOrigins(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
            yield break;
        if (uri.HostNameType is not UriHostNameType.Dns || !uri.Host.Contains('.'))
            yield break;

        var siblingHost = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
            ? uri.Host["www.".Length..]
            : $"www.{uri.Host}";

        // Preserve a non-default port; drop the implicit one so the origin string stays canonical.
        var port = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
        yield return $"{uri.Scheme}://{siblingHost}{port}";
    }
}
