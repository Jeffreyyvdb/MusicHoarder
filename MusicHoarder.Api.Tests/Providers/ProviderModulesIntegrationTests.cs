using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.AppleMusic;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.CleanEdits;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Enrichment.AlbumTracklist;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.AppleMusic;
using MusicHoarder.Api.Tests.Artwork;
using MusicHoarder.Api.Tests.CleanEdits;

namespace MusicHoarder.Api.Tests.Providers;

/// <summary>
/// End-to-end unit coverage proving each refactored provider category respects runtime enable/disable
/// toggles AND fallback priority reordering via <see cref="IProviderRegistry"/>, and never poisons
/// cooldown/NotFound state when all modules in a category are turned off.
/// </summary>
[Collection(ITunesThrottleCollection.Name)]
public class ProviderModulesIntegrationTests
{
    // Its backoff window is process-wide, and a test that opened one leaves it open.
    public ProviderModulesIntegrationTests() => ITunesThrottle.ResetBackoffForTests();

    private static readonly Guid Owner = WellKnownUsers.OwnerId;

    // ── Lyrics ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task LyricsFetcher_RespectsRuntimePriorityOrder_SyncedUpgrade_AndSkipsWhenAllDisabled()
    {
        var registry = new StaticProviderRegistry(
        [
            Descriptor(ProviderModuleIds.LyricsLrcLib, ProviderCategory.Lyrics, 100, true),
            Descriptor(ProviderModuleIds.LyricsAppleMusic, ProviderCategory.Lyrics, 200, true),
            Descriptor(ProviderModuleIds.LyricsGenius, ProviderCategory.Lyrics, 300, true),
        ]);

        var orderCalled = new List<string>();
        var lrcLibSynced = true;
        var appleSynced = true;

        var lrclib = new FakeLyricsProvider(
            ProviderModuleIds.LyricsLrcLib,
            supportsSynced: true,
            onFetch: _ =>
            {
                orderCalled.Add("lrclib");
                return new LyricsResult(
                    SyncedLyrics: lrcLibSynced ? "[00:01.00] from lrclib" : null,
                    PlainLyrics: "from lrclib",
                    IsInstrumental: false,
                    Origin: LyricsOrigin.Lrclib);
            });
        var apple = new FakeLyricsProvider(
            ProviderModuleIds.LyricsAppleMusic,
            supportsSynced: true,
            onFetch: _ =>
            {
                orderCalled.Add("apple");
                return new LyricsResult(
                    SyncedLyrics: appleSynced ? "[00:01.00] from apple" : null,
                    PlainLyrics: "from apple",
                    IsInstrumental: false,
                    Origin: LyricsOrigin.AppleMusic);
            });
        var genius = new FakeLyricsProvider(
            ProviderModuleIds.LyricsGenius,
            supportsSynced: false,
            onFetch: _ =>
            {
                orderCalled.Add("genius");
                return new LyricsResult(SyncedLyrics: null, PlainLyrics: "from genius", IsInstrumental: false, Origin: LyricsOrigin.Genius);
            });

        var fetcher = new LyricsFetcher([lrclib, apple, genius], registry);
        var song = MakeSong("/a.mp3", "Artist", "Song");

        // 1. Default order with LRCLIB synced: LRCLIB wins immediately without calling Apple or Genius.
        var defaultOutcome = await fetcher.FetchAsync(song, songHasNoLyrics: true);
        Assert.False(defaultOutcome.Skipped);
        Assert.Equal(LyricsOrigin.Lrclib, defaultOutcome.Result?.Origin);
        Assert.Equal(["lrclib"], orderCalled);

        // 2. LRCLIB plain-only + Apple Music synced: Apple's synced lyrics beat LRCLIB's plain text.
        orderCalled.Clear();
        lrcLibSynced = false;
        var upgradedOutcome = await fetcher.FetchAsync(song, songHasNoLyrics: true);
        Assert.Equal(LyricsOrigin.AppleMusic, upgradedOutcome.Result?.Origin);
        Assert.Equal(["lrclib", "apple"], orderCalled);

        // 3. Reorder Apple Music ahead of LRCLIB when both have synced: Apple answers first without calling LRCLIB.
        orderCalled.Clear();
        lrcLibSynced = true;
        await registry.ReorderCategoryAsync(
            ProviderCategory.Lyrics,
            [ProviderModuleIds.LyricsAppleMusic, ProviderModuleIds.LyricsLrcLib, ProviderModuleIds.LyricsGenius]);
        var appleFirst = await fetcher.FetchAsync(song, songHasNoLyrics: true);
        Assert.Equal(LyricsOrigin.AppleMusic, appleFirst.Result?.Origin);
        Assert.Equal(["apple"], orderCalled);

        // 4. Toggle Apple Music off at runtime: LRCLIB runs next.
        orderCalled.Clear();
        await registry.SetEnabledAsync(ProviderModuleIds.LyricsAppleMusic, false);
        var appleDisabled = await fetcher.FetchAsync(song, songHasNoLyrics: true);
        Assert.Equal(LyricsOrigin.Lrclib, appleDisabled.Result?.Origin);
        Assert.Equal(["lrclib"], orderCalled);

        // 5. Reorder Genius ahead of LRCLIB when neither has synced: Genius plain text wins in priority order.
        orderCalled.Clear();
        lrcLibSynced = false;
        await registry.ReorderCategoryAsync(
            ProviderCategory.Lyrics,
            [ProviderModuleIds.LyricsGenius, ProviderModuleIds.LyricsLrcLib, ProviderModuleIds.LyricsAppleMusic]);
        var geniusFirstPlain = await fetcher.FetchAsync(song, songHasNoLyrics: true);
        Assert.Equal(LyricsOrigin.Genius, geniusFirstPlain.Result?.Origin);
        Assert.Equal(["genius", "lrclib"], orderCalled);

        // 6. Disable all three -> returns Skipped without calling any provider.
        orderCalled.Clear();
        await registry.SetEnabledAsync(ProviderModuleIds.LyricsLrcLib, false);
        await registry.SetEnabledAsync(ProviderModuleIds.LyricsGenius, false);
        var disabledOutcome = await fetcher.FetchAsync(song, songHasNoLyrics: true);
        Assert.True(disabledOutcome.Skipped);
        Assert.Null(disabledOutcome.Result);
        Assert.Empty(orderCalled);
    }

    // ── Album Covers ───────────────────────────────────────────────────────────

    [Fact]
    public async Task ExternalCoverArtFetcher_RespectsRuntimePriorityOrder_AndReturnsSkippedWhenAllDisabled()
    {
        var registry = new StaticProviderRegistry(
        [
            Descriptor(ProviderModuleIds.CoverSpotify, ProviderCategory.AlbumCover, 100, true),
            Descriptor(ProviderModuleIds.CoverDeezer, ProviderCategory.AlbumCover, 200, true),
        ]);

        var calls = new List<string>();
        var spotify = new FakeCoverProvider(ProviderModuleIds.CoverSpotify, "spotify", _ =>
        {
            calls.Add("spotify");
            return new FetchedCoverArt([1, 2, 3], "image/jpeg", "spotify");
        });
        var deezer = new FakeCoverProvider(ProviderModuleIds.CoverDeezer, "deezer", _ =>
        {
            calls.Add("deezer");
            return new FetchedCoverArt([4, 5, 6], "image/jpeg", "deezer");
        });

        var fetcher = new ExternalCoverArtFetcher(
            [spotify, deezer],
            new NullSpotifyCredentialsProvider(),
            registry,
            NullLogger<ExternalCoverArtFetcher>.Instance);

        var query = new ExternalCoverArtQuery(null, null, "Artist", "Album");

        // Reorder Deezer ahead of Spotify -> Deezer wins without calling Spotify.
        await registry.ReorderCategoryAsync(ProviderCategory.AlbumCover, [ProviderModuleIds.CoverDeezer, ProviderModuleIds.CoverSpotify]);
        var reordered = await fetcher.FetchAsync(query);
        Assert.False(reordered.Skipped);
        Assert.Equal("deezer", reordered.Cover?.Source);
        Assert.Equal(["deezer"], calls);

        // Disable all cover providers -> Skipped = true (so sweep doesn't write NotFound cooldown).
        calls.Clear();
        await registry.SetEnabledAsync(ProviderModuleIds.CoverSpotify, false);
        await registry.SetEnabledAsync(ProviderModuleIds.CoverDeezer, false);
        var skipped = await fetcher.FetchAsync(query);
        Assert.True(skipped.Skipped);
        Assert.Null(skipped.Cover);
        Assert.Empty(calls);
    }

    // ── Artist Portraits ───────────────────────────────────────────────────────

    [Fact]
    public async Task ArtistImageService_RespectsPriorityOrder_HigherPriorityRateLimitFallback_AndAllDisabledSkip()
    {
        var registry = new StaticProviderRegistry(
        [
            Descriptor(ProviderModuleIds.ArtistImageSpotify, ProviderCategory.ArtistImage, 100, true),
            Descriptor(ProviderModuleIds.ArtistImageDeezer, ProviderCategory.ArtistImage, 200, true),
        ]);

        var spotifyThrowsRateLimit = false;
        var deezerThrowsRateLimit = false;
        var calls = new List<string>();

        var spotify = new FakeArtistImageProvider(ProviderModuleIds.ArtistImageSpotify, "spotify", _ =>
        {
            calls.Add("spotify");
            if (spotifyThrowsRateLimit) throw new ProviderRateLimitedException(TimeSpan.FromSeconds(30));
            return new ArtistImageCandidate("https://cdn.example/spotify.jpg", "https://cdn.example/spotify-xl.jpg", "spotify");
        });
        var deezer = new FakeArtistImageProvider(ProviderModuleIds.ArtistImageDeezer, "deezer", _ =>
        {
            calls.Add("deezer");
            if (deezerThrowsRateLimit) throw new ProviderRateLimitedException(TimeSpan.FromSeconds(30));
            return new ArtistImageCandidate("https://cdn.example/deezer.jpg", "https://cdn.example/deezer-xl.jpg", "deezer");
        });

        await using var db = CreateDb();
        var service = new ArtistImageService(
            db,
            [spotify, deezer],
            new AlwaysKnownArtistIndex(),
            new NoopArtistImagePrefetcher(),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "/src",
                DestinationDirectory = "/dst",
                EnableArtistImages = true,
            }),
            registry,
            new EveryArtistName(),
            NullLogger<ArtistImageService>.Instance);

        // 1. Reorder Deezer ahead of Spotify -> Deezer is tried first and persisted.
        await registry.ReorderCategoryAsync(
            ProviderCategory.ArtistImage,
            [ProviderModuleIds.ArtistImageDeezer, ProviderModuleIds.ArtistImageSpotify]);

        await service.RefreshAsync("Daft Punk");
        var row = await db.ArtistImages.SingleAsync(a => a.NormalizedName == "daft punk");
        Assert.Equal("deezer", row.Source);
        Assert.Equal(["deezer"], calls);

        // 2. When #1 (Deezer) is rate-limited, #2 (Spotify) serves as fallback with UnixEpoch so #1 is retried later.
        calls.Clear();
        deezerThrowsRateLimit = true;
        await service.RefreshAsync("Justice");
        var fallbackRow = await db.ArtistImages.SingleAsync(a => a.NormalizedName == "justice");
        Assert.Equal("spotify", fallbackRow.Source);
        Assert.Equal(DateTime.UnixEpoch, fallbackRow.FetchedAtUtc);
        Assert.Equal(["deezer", "spotify"], calls);

        // 3. When all artist image providers are disabled, RefreshAsync skips without writing a negative cache row.
        calls.Clear();
        await registry.SetEnabledAsync(ProviderModuleIds.ArtistImageSpotify, false);
        await registry.SetEnabledAsync(ProviderModuleIds.ArtistImageDeezer, false);
        await service.RefreshAsync("Kavinsky");
        Assert.Empty(calls);
        Assert.Null(await db.ArtistImages.FirstOrDefaultAsync(a => a.NormalizedName == "kavinsky"));
    }

    // ── Downloads ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task WishlistDownloadProcessor_RespectsRuntimeDownloadOrder_AndLeavesItemsPendingWhenAllDisabled()
    {
        var registry = new StaticProviderRegistry(
        [
            Descriptor(ProviderModuleIds.DownloadSpotiFlac, ProviderCategory.Download, 100, true),
            Descriptor(ProviderModuleIds.DownloadSlskd, ProviderCategory.Download, 200, true),
            Descriptor(ProviderModuleIds.DownloadYtDlp, ProviderCategory.Download, 300, true),
            Descriptor(ProviderModuleIds.MusicVideoYouTube, ProviderCategory.MusicVideo, 100, false, supportsOrdering: false),
        ]);

        var calls = new List<string>();
        var spotiflac = new NamedFakeDownloadProvider("spotiflac", _ =>
        {
            calls.Add("spotiflac");
            return DownloadResult.Ok("/dl/spotiflac.flac");
        });
        var slskd = new NamedFakeDownloadProvider("slskd", _ =>
        {
            calls.Add("slskd");
            return DownloadResult.Ok("/dl/slskd.flac");
        });
        var ytdlp = new NamedFakeDownloadProvider("yt-dlp", _ =>
        {
            calls.Add("yt-dlp");
            return DownloadResult.Ok("/dl/ytdlp.opus");
        });

        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/src",
            DestinationDirectory = "/dst",
            DownloadDirectory = "/dl",
            DownloadProvider = "spotiflac",
            WishlistDownloadBatchSize = 10,
        });

        var processor = new WishlistDownloadProcessor(
            [spotiflac, slskd, ytdlp],
            new DownloadProgressTracker(),
            new NoopMusicVideoDownloader(),
            new MusicVideoChannel(),
            new NoopArtworkEmbedder(),
            new AudioAssetRegistry(options, TimeProvider.System, NullLogger<AudioAssetRegistry>.Instance),
            MusicHoarder.Api.Tests.Download.TestDownloadedSongRows.Create(),
            options,
            NullLogger<WishlistDownloadProcessor>.Instance,
            registry);

        // 1. Reorder Soulseek ahead of SpotiFLAC and YouTube -> Soulseek handles the item.
        await registry.ReorderCategoryAsync(
            ProviderCategory.Download,
            [ProviderModuleIds.DownloadSlskd, ProviderModuleIds.DownloadSpotiFlac, ProviderModuleIds.DownloadYtDlp]);

        await using (var db = CreateDb())
        {
            db.WishlistItems.Add(MakeWishlistItem("t-1"));
            await db.SaveChangesAsync();

            var (processed, downloaded) = await processor.ProcessBatchAsync(db, Owner, CancellationToken.None);
            Assert.Equal(1, processed);
            Assert.Equal(1, downloaded);
            Assert.Equal(["slskd"], calls);

            var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
            Assert.Equal(WishlistItemStatus.Downloaded, item.Status);
            Assert.Equal("slskd", item.DownloadProvider);
        }

        // 2. Disable ALL download providers -> item stays Pending (never silently falls back to yt-dlp).
        calls.Clear();
        await registry.SetEnabledAsync(ProviderModuleIds.DownloadSpotiFlac, false);
        await registry.SetEnabledAsync(ProviderModuleIds.DownloadSlskd, false);
        await registry.SetEnabledAsync(ProviderModuleIds.DownloadYtDlp, false);

        await using (var db = CreateDb())
        {
            db.WishlistItems.Add(MakeWishlistItem("t-2"));
            await db.SaveChangesAsync();

            var (processed, downloaded) = await processor.ProcessBatchAsync(db, Owner, CancellationToken.None);
            Assert.Equal(0, processed);
            Assert.Equal(0, downloaded);
            Assert.Empty(calls);

            var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
            Assert.Equal(WishlistItemStatus.Pending, item.Status);
        }
    }

    // ── Quality Upgrades ───────────────────────────────────────────────────────

    [Fact]
    public async Task QualityUpgradeService_RespectsRuntimeUpgradeOrder()
    {
        var registry = new StaticProviderRegistry(
        [
            Descriptor(ProviderModuleIds.UpgradeSpotiFlac, ProviderCategory.QualityUpgrade, 100, true),
            Descriptor(ProviderModuleIds.UpgradeSlskd, ProviderCategory.QualityUpgrade, 200, true),
        ]);

        var calls = new List<string>();
        var spotiflac = new FakeUpgradeProvider("spotiflac", _ =>
        {
            calls.Add("spotiflac");
            return DownloadResult.Missing("no match");
        });
        var slskd = new FakeUpgradeProvider("slskd", _ =>
        {
            calls.Add("slskd");
            return DownloadResult.Missing("no match");
        });

        await using var db = CreateDb();
        var song = MakeSong("/src/song.mp3", "Artist", "Song");
        song.Id = 1;
        song.Bitrate = 128;
        db.Songs.Add(song);
        db.UpgradeRequests.Add(new UpgradeRequest
        {
            Id = 10,
            OwnerUserId = Owner,
            SongId = 1,
            Status = UpgradeRequestStatus.Queued,
            CreatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var service = new QualityUpgradeService(
            db,
            [spotiflac, slskd],
            [],
            new JobManager(),
            new FixedOwnerLookup(Owner),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "/src",
                DestinationDirectory = "/dst",
                DownloadDirectory = Path.GetTempPath(),
            }),
            new AcceptingVerifier(),
            NullLogger<QualityUpgradeService>.Instance,
            registry);

        // Reorder slskd ahead of spotiflac and verify slskd is tried first.
        await registry.ReorderCategoryAsync(
            ProviderCategory.QualityUpgrade,
            [ProviderModuleIds.UpgradeSlskd, ProviderModuleIds.UpgradeSpotiFlac]);

        await service.ProcessRequestAsync(10, CancellationToken.None);
        Assert.Equal(["slskd", "spotiflac"], calls);
    }

    [Fact]
    public async Task QualityUpgrade_StaysQueued_WhenTheOnlyProviderSwitchedOnReplacesCleanEdits()
    {
        var registry = new StaticProviderRegistry(
            [Descriptor(ProviderModuleIds.UpgradeYtDlp, ProviderCategory.QualityUpgrade, 300, true)]);
        await using var db = CreateDb();
        var song = MakeSong("/src/song.mp3", "Artist", "Song");
        song.Id = 1;
        db.Songs.Add(song);
        db.UpgradeRequests.Add(new UpgradeRequest { Id = 10, OwnerUserId = Owner, SongId = 1, CreatedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var service = new QualityUpgradeService(
            db,
            [new FakeUpgradeProvider("yt-dlp", _ => throw new InvalidOperationException("must not run")) { OnlyReplacesCleanEdits = true }],
            [],
            new JobManager(),
            new FixedOwnerLookup(Owner),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "/src",
                DestinationDirectory = "/dst",
                DownloadDirectory = Path.GetTempPath(),
            }),
            new AcceptingVerifier(),
            NullLogger<QualityUpgradeService>.Instance,
            registry);

        Assert.False(await service.ProcessRequestAsync(10, CancellationToken.None));
        Assert.Equal(UpgradeRequestStatus.Queued, (await db.UpgradeRequests.IgnoreQueryFilters().SingleAsync()).Status);
    }

    // ── Clean-Edit References ──────────────────────────────────────────────────

    [Fact]
    public async Task EditionReferenceClient_RespectsRuntimeOrderAndAllDisabledReturnsIncomplete()
    {
        var registry = new StaticProviderRegistry(
        [
            Descriptor(ProviderModuleIds.CleanEditITunes, ProviderCategory.CleanEditReference, 100, true),
            Descriptor(ProviderModuleIds.CleanEditDeezer, ProviderCategory.CleanEditReference, 200, true),
        ]);

        var requestedHosts = new List<string>();
        using var http = new HttpClient(new StubHttpHandler(req =>
        {
            requestedHosts.Add(req.RequestUri!.Host);
            var json = req.RequestUri.Host.Contains("deezer", StringComparison.OrdinalIgnoreCase)
                ? """{"data":[]}"""
                : """{"results":[]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }));

        var client = new EditionReferenceClient(
            http,
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "/src",
                DestinationDirectory = "/dst",
            }),
            NullLogger<EditionReferenceClient>.Instance,
            deezerInterval: TimeSpan.Zero,
            providerRegistry: registry);

        var query = new ReferenceQuery("Artist", "Song", null, [200]);

        // Reorder Deezer before Apple Music/iTunes -> Deezer host hit first.
        await registry.ReorderCategoryAsync(
            ProviderCategory.CleanEditReference,
            [ProviderModuleIds.CleanEditDeezer, ProviderModuleIds.CleanEditITunes]);

        await client.FindAsync(query, CancellationToken.None);
        Assert.Equal(2, requestedHosts.Count);
        Assert.Contains("deezer", requestedHosts[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("apple", requestedHosts[1], StringComparison.OrdinalIgnoreCase);

        // Disable both -> returns Incomplete with zero HTTP calls.
        requestedHosts.Clear();
        await registry.SetEnabledAsync(ProviderModuleIds.CleanEditDeezer, false);
        await registry.SetEnabledAsync(ProviderModuleIds.CleanEditITunes, false);

        var disabled = await client.FindAsync(query, CancellationToken.None);
        Assert.True(disabled.Incomplete);
        Assert.Empty(disabled.References);
        Assert.Empty(requestedHosts);
    }

    // ── Album Tracklists ───────────────────────────────────────────────────────

    [Fact]
    public async Task CanonicalAlbumFetchService_SkipsWithoutNotFoundWhenAllProvidersDisabled()
    {
        var dbName = Guid.NewGuid().ToString("N");
        await using (var seed = CreateDb(dbName))
        {
            var song = MakeSong("/src/1.flac", "Daft Punk", "One More Time");
            song.AlbumArtist = "Daft Punk";
            song.Album = "Discovery";
            song.EnrichmentStatus = EnrichmentStatus.Matched;
            seed.Songs.Add(song);
            await seed.SaveChangesAsync();
        }

        var registry = new StaticProviderRegistry(
        [
            Descriptor(ProviderModuleIds.TracklistMusicBrainz, ProviderCategory.AlbumTracklist, 100, false),
        ]);

        var providerCalls = 0;
        var provider = new FakeTracklistProvider(() => Interlocked.Increment(ref providerCalls));
        var svc = new CanonicalAlbumFetchService(
            new DbNameScopeFactory(dbName),
            [provider],
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "/src",
                DestinationDirectory = "/dst",
                EnableCanonicalAlbumFetch = true,
            }),
            NullLogger<CanonicalAlbumFetchService>.Instance,
            registry);

        var fetched = await svc.RunSweepAsync(CancellationToken.None);
        Assert.Equal(0, fetched);
        Assert.Equal(0, providerCalls);

        await using var verify = CreateDb(dbName);
        Assert.Empty(await verify.CanonicalAlbums.ToListAsync());
    }

    // ── Helpers & Fakes ────────────────────────────────────────────────────────

    private static MusicHoarderDbContext CreateDb(string? name = null) =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(name ?? Guid.NewGuid().ToString("N")).Options);

    private static ProviderModuleDescriptor Descriptor(
        string id, ProviderCategory category, int priority, bool enabled, bool supportsOrdering = true) =>
        new(id, category, id, id, () => priority, () => enabled, supportsOrdering);

    private static SongMetadata MakeSong(string path, string artist, string title) => new()
    {
        OwnerUserId = Owner,
        Artist = artist,
        Title = title,
        SourcePath = path,
        FileName = Path.GetFileName(path),
        Extension = Path.GetExtension(path),
        FileSizeBytes = 1024,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
    };

    private static WishlistItem MakeWishlistItem(string trackId) => new()
    {
        OwnerUserId = Owner,
        SpotifyTrackId = trackId,
        Title = "Title",
        Artist = "Artist",
        Album = "Album",
        DurationMs = 200_000,
        Status = WishlistItemStatus.Pending,
        CreatedAtUtc = DateTime.UtcNow,
        UpdatedAtUtc = DateTime.UtcNow,
    };

    private sealed class FakeLyricsProvider(string moduleId, bool supportsSynced, Func<SongMetadata, LyricsResult?> onFetch)
        : ILyricsProvider
    {
        public string ModuleId => moduleId;
        public string Name => moduleId;
        public bool SupportsSyncedLyrics => supportsSynced;
        public Task<LyricsResult?> FetchLyricsAsync(SongMetadata song, CancellationToken ct = default)
            => Task.FromResult(onFetch(song));
    }

    private sealed class FakeCoverProvider(string moduleId, string source, Func<ExternalCoverArtQuery, FetchedCoverArt?> onFetch)
        : ICoverArtProvider
    {
        public string ModuleId => moduleId;
        public string Source => source;
        public bool CanHandle(ExternalCoverArtQuery query) => true;
        public Task<FetchedCoverArt?> FetchAsync(ExternalCoverArtQuery query, CancellationToken ct = default)
            => Task.FromResult(onFetch(query));
    }

    private sealed class FakeArtistImageProvider(string moduleId, string source, Func<string, ArtistImageCandidate?> onFetch)
        : IArtistImageProvider
    {
        public string ModuleId => moduleId;
        public string Source => source;
        public Task<ArtistImageCandidate?> FetchAsync(string artistName, CancellationToken ct = default)
            => Task.FromResult(onFetch(artistName));
    }

    private sealed class NullSpotifyCredentialsProvider : ISpotifyAppCredentialsProvider
    {
        public Task<(string? ClientId, string? ClientSecret)> ResolveAsync(CancellationToken ct = default)
            => Task.FromResult<(string?, string?)>((null, null));
    }

    private sealed class AlwaysKnownArtistIndex : IKnownArtistIndex
    {
        public bool IsKnown(string normalizedName) => true;
        public string? DisplayNameFor(string normalizedName) => normalizedName;
        public IReadOnlyDictionary<string, string> All { get; } = new Dictionary<string, string>();
        public Task RefreshAsync(MusicHoarderDbContext db, CancellationToken ct) => Task.CompletedTask;
        public void Add(string displayName) { }
    }

    private sealed class NoopArtistImagePrefetcher : IArtistImagePrefetcher
    {
        public void Enqueue(string name) { }
        public Task<string?> ReadAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult<string?>(null);
        public void Release(string name) { }
        public int PendingCount => 0;
    }

    private sealed class NamedFakeDownloadProvider(string name, Func<DownloadRequest, DownloadResult> fn) : IDownloadProvider
    {
        public string Name => name;
        public Task<DownloadResult> DownloadAsync(DownloadRequest req, CancellationToken ct)
            => Task.FromResult(fn(req));
    }

    private sealed class FakeUpgradeProvider(string name, Func<DownloadRequest, DownloadResult> fn) : IUpgradeProvider
    {
        public string Name => name;
        public bool OnlyReplacesCleanEdits { get; init; }
        public bool CanUpgrade(UpgradeFloor floor) => true;
        public Task<DownloadResult> DownloadBetterAsync(DownloadRequest req, UpgradeFloor floor, CancellationToken ct)
            => Task.FromResult(fn(req));
    }

    private sealed class NoopMusicVideoDownloader : IMusicVideoDownloader
    {
        public Task<MusicVideoDownloadResult> DownloadAsync(MusicVideoFetchRequest request, CancellationToken ct)
            => Task.FromResult(MusicVideoDownloadResult.Failed("noop"));
        public Task<IReadOnlyList<MusicVideoCandidate>> SuggestAsync(MusicVideoFetchRequest request, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<MusicVideoCandidate>>([]);
        public string ResolveVideoDirectory() => "";
    }

    private sealed class NoopArtworkEmbedder : IDownloadArtworkEmbedder
    {
        public Task<bool> EmbedAsync(string filePath, string? imageUrl, Guid requestedBy, CancellationToken ct = default)
            => Task.FromResult(false);
    }

    private sealed class FixedOwnerLookup(Guid ownerId) : IOwnerLookupService
    {
        public Guid OwnerUserId => ownerId;
        public Task<Guid> GetOwnerUserIdAsync(CancellationToken ct = default) => Task.FromResult(ownerId);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class FakeTracklistProvider(Action onFetch) : IAlbumTracklistProvider
    {
        public EnrichmentProvider Source => EnrichmentProvider.MusicBrainzWeb;
        public bool IsEnabled(MusicEnricherOptions options) => true;
        public Task<AlbumTracklistCandidate?> FetchAsync(AlbumQuery query, CancellationToken ct = default)
        {
            onFetch();
            return Task.FromResult<AlbumTracklistCandidate?>(null);
        }
    }

    private sealed class DbNameScopeFactory(string dbName) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(CreateDb(dbName));
        private sealed class Scope(MusicHoarderDbContext db) : IServiceScope
        {
            public IServiceProvider ServiceProvider { get; } = new Provider(db);
            public void Dispose() => db.Dispose();
        }
        private sealed class Provider(MusicHoarderDbContext db) : IServiceProvider
        {
            public object? GetService(Type serviceType) =>
                serviceType == typeof(MusicHoarderDbContext) ? db : null;
        }
    }
}
