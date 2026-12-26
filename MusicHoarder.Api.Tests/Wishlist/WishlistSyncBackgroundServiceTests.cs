using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Settings;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Tests.Wishlist;

public class WishlistSyncBackgroundServiceTests
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;

    [Fact]
    public async Task SyncOnce_WithBothDownloadFlags_KicksDownloadWhenItemsAdded()
    {
        var jobManager = new JobManager();
        var (svc, _) = BuildService(jobManager, enableDownloads: true, autoDownload: true,
            liked: [Track("a", "Song A"), Track("b", "Song B")]);

        var added = await svc.SyncOnceAsync(full: true, CancellationToken.None);

        Assert.Equal(2, added);
        Assert.Equal("Running", jobManager.GetStepSnapshot(JobType.Download).Status);
    }

    [Fact]
    public async Task SyncOnce_WithDownloadsDisabled_DoesNotKickDownload()
    {
        var jobManager = new JobManager();
        var (svc, _) = BuildService(jobManager, enableDownloads: false, autoDownload: true,
            liked: [Track("a", "Song A")]);

        var added = await svc.SyncOnceAsync(full: true, CancellationToken.None);

        Assert.Equal(1, added);
        Assert.Equal("Idle", jobManager.GetStepSnapshot(JobType.Download).Status);
    }

    [Fact]
    public async Task SyncOnce_WithAutoDownloadOff_DoesNotKickDownload()
    {
        var jobManager = new JobManager();
        var (svc, _) = BuildService(jobManager, enableDownloads: true, autoDownload: false,
            liked: [Track("a", "Song A")]);

        var added = await svc.SyncOnceAsync(full: true, CancellationToken.None);

        Assert.Equal(1, added);
        Assert.Equal("Idle", jobManager.GetStepSnapshot(JobType.Download).Status);
    }

    [Fact]
    public async Task SyncOnce_InBackgroundScopeWhereFilterHidesSettings_StillSyncs()
    {
        // Regression for the auto-sync-of-new-likes outage: the hosted service runs in a scope with
        // no HTTP user, so the SpotifySettings multi-tenant query filter resolves to
        // OwnerUserId == <current scope user> != the owner. If the "connected" gate doesn't bypass the
        // filter (IgnoreQueryFilters), it reads false and the sweep returns 0 forever — new likes never
        // land on the wishlist. We model that with a non-owner accessor on the scope's DbContext; the
        // owner's settings/source rows are therefore hidden unless the gate bypasses filters.
        var jobManager = new JobManager();
        var (svc, _) = BuildService(jobManager, enableDownloads: true, autoDownload: true,
            liked: [Track("a", "Song A")],
            scopeUser: new TestCurrentUserAccessor(TestCurrentUserAccessor.DemoUser));

        var added = await svc.SyncOnceAsync(full: true, CancellationToken.None);

        Assert.Equal(1, added);
    }

    [Fact]
    public async Task SyncOnce_WithNoNewItems_DoesNotKickDownload()
    {
        var jobManager = new JobManager();
        var (svc, db) = BuildService(jobManager, enableDownloads: true, autoDownload: true,
            liked: [Track("a", "Song A")]);
        // Pre-seed the only liked track so the sweep adds nothing.
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = Owner,
            SpotifyTrackId = "a",
            Title = "Song A",
            Artist = "Artist",
            Status = WishlistItemStatus.Pending,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var added = await svc.SyncOnceAsync(full: true, CancellationToken.None);

        Assert.Equal(0, added);
        Assert.Equal("Idle", jobManager.GetStepSnapshot(JobType.Download).Status);
    }

    [Fact]
    public async Task SyncOnce_SpotifyDisconnected_StillSyncsDeezerAutoSyncSource()
    {
        // A Deezer-only user: Spotify isn't connected, but their subscribed Deezer playlist must still
        // resync (Deezer uses the free public API, not the Spotify account).
        var jobManager = new JobManager();
        var deezer = new MusicHoarder.Api.Tests.Deezer.FakeDeezerCatalogService();
        deezer.Playlists["pl1"] = new MusicHoarder.Api.Deezer.DeezerPlaylistSummary(
            "pl1", "RapCaviar", null, null, 1, null, "chk-1");
        deezer.PlaylistTracks["pl1"] =
            [new MusicHoarder.Api.Deezer.DeezerPlaylistTrack("d1", "Song One", "Artist A", null, 200_000, null)];

        var (svc, db) = BuildService(jobManager, enableDownloads: false, autoDownload: false,
            liked: [], spotifyConnected: false, deezer: deezer,
            seedExtra: ctx => ctx.WishlistSources.Add(new WishlistSource
            {
                OwnerUserId = Owner,
                SourceType = WishlistSourceType.DeezerPlaylist,
                DeezerPlaylistId = "pl1",
                Name = "RapCaviar",
                AutoSync = true,
                CreatedAtUtc = DateTime.UtcNow,
            }));

        var added = await svc.SyncOnceAsync(full: true, CancellationToken.None);

        Assert.Equal(1, added);
        Assert.Equal(1, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task SyncOnce_NeverTouchesAnImportedList_EvenWithAutoSyncSetOnIt()
    {
        var (svc, db) = BuildService(new JobManager(), enableDownloads: false, autoDownload: false, liked: [],
            seedExtra: ctx => ctx.WishlistSources.Add(new WishlistSource
            {
                OwnerUserId = Owner,
                SourceType = WishlistSourceType.ImportedList,
                ImportKey = "key",
                Name = "Road Trip",
                AutoSync = true,
                CreatedAtUtc = DateTime.UtcNow,
            }));

        await svc.SyncOnceAsync(full: true, CancellationToken.None);

        var imported = await db.WishlistSources.IgnoreQueryFilters()
            .SingleAsync(s => s.SourceType == WishlistSourceType.ImportedList);
        Assert.Null(imported.LastSyncedAtUtc);
    }

    [Fact]
    public async Task SyncOnce_SpotifyDisconnected_StillSyncsYouTubeAutoSyncSource()
    {
        // A YouTube playlist is read from its public page, so it keeps syncing without Spotify.
        var jobManager = new JobManager();
        var youTube = new MusicHoarder.Api.Tests.Import.FakeYouTubePlaylistReader();
        youTube.Playlists["PLcool"] = MusicHoarder.Api.Tests.Import.FakeYouTubePlaylistReader.Playlist("PLcool", "Cool music",
            new MusicHoarder.Api.Import.YouTubePlaylistEntry("aaaaaaaaaaa", "Artist - Song", 200_000));

        var (svc, db) = BuildService(jobManager, enableDownloads: true, autoDownload: true,
            liked: [], spotifyConnected: false, youTube: youTube,
            seedExtra: ctx => ctx.WishlistSources.Add(new WishlistSource
            {
                OwnerUserId = Owner,
                SourceType = WishlistSourceType.YouTubePlaylist,
                YouTubePlaylistId = "PLcool",
                Name = "Cool music",
                AutoSync = true,
                CreatedAtUtc = DateTime.UtcNow,
            }));

        var added = await svc.SyncOnceAsync(full: true, CancellationToken.None);

        Assert.Equal(1, added);
        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("aaaaaaaaaaa", item.YouTubeVideoId);
        // New videos wake the downloader, as new likes do.
        Assert.Equal("Running", jobManager.GetStepSnapshot(JobType.Download).Status);
    }

    [Theory]
    [InlineData(StorageMode.Hosted, 1)]
    [InlineData(StorageMode.Folders, 0)]
    public async Task SyncOnce_SyncsAMembersPublicSources_ButNeverThroughTheLibraryOwnersSpotify(
        StorageMode storageMode, int expectedForMember)
    {
        var member = TestUsers.FriendId;
        var jobManager = new JobManager();
        jobManager.PauseStep(JobType.Download);
        var youTube = new MusicHoarder.Api.Tests.Import.FakeYouTubePlaylistReader();
        youTube.Playlists["PLtheirs"] = MusicHoarder.Api.Tests.Import.FakeYouTubePlaylistReader.Playlist("PLtheirs", "Theirs",
            new MusicHoarder.Api.Import.YouTubePlaylistEntry("bbbbbbbbbbb", "Artist - Song", 200_000));

        // The library owner's Spotify is connected and has likes; a member's Liked Songs or Spotify
        // playlist source would read that account.
        var (svc, db) = BuildService(jobManager, enableDownloads: true, autoDownload: true,
            liked: [], youTube: youTube, storageMode: storageMode,
            seedExtra: ctx =>
            {
                ctx.Users.Add(MusicHoarder.Api.Tests.Persistence.DownloadOwnersTests.Account(
                    member, UserRole.Member, Capability.DownloadMusic));
                ctx.WishlistSources.AddRange(
                    Source(WishlistSourceType.YouTubePlaylist, s => s.YouTubePlaylistId = "PLtheirs"),
                    Source(WishlistSourceType.LikedSongs, _ => { }),
                    Source(WishlistSourceType.Playlist, s => s.SpotifyPlaylistId = "sp1"));
            });

        var added = await svc.SyncOnceAsync(full: true, CancellationToken.None);

        Assert.Equal(expectedForMember, added);
        var items = await db.WishlistItems.IgnoreQueryFilters().ToListAsync();
        Assert.Equal(expectedForMember, items.Count);
        Assert.All(items, i => Assert.Equal((member, "bbbbbbbbbbb"), (i.OwnerUserId, i.YouTubeVideoId)));
        var spotifySources = await db.WishlistSources.IgnoreQueryFilters()
            .Where(s => s.OwnerUserId == member && s.SourceType != WishlistSourceType.YouTubePlaylist).ToListAsync();
        Assert.All(spotifySources, s => Assert.Null(s.LastSyncedAtUtc));
        // Another account's new items never start the Download job: that would clear the pause.
        Assert.True(jobManager.IsStepPaused(JobType.Download));

        WishlistSource Source(WishlistSourceType type, Action<WishlistSource> configure)
        {
            var source = new WishlistSource
            {
                OwnerUserId = member,
                SourceType = type,
                Name = type.ToString(),
                AutoSync = true,
                CreatedAtUtc = DateTime.UtcNow,
            };
            configure(source);
            return source;
        }
    }

    [Fact]
    public async Task SyncOnce_FastPoll_LeavesYouTubePlaylistsToTheFullSweep()
    {
        // The fast poll exists for Spotify likes; a playlist read costs YouTube requests, so it waits.
        var jobManager = new JobManager();
        var youTube = new MusicHoarder.Api.Tests.Import.FakeYouTubePlaylistReader();
        youTube.Playlists["PLcool"] = MusicHoarder.Api.Tests.Import.FakeYouTubePlaylistReader.Playlist("PLcool", "Cool music",
            new MusicHoarder.Api.Import.YouTubePlaylistEntry("aaaaaaaaaaa", "Artist - Song", 200_000));

        var (svc, _) = BuildService(jobManager, enableDownloads: false, autoDownload: false,
            liked: [], youTube: youTube,
            seedExtra: ctx => ctx.WishlistSources.Add(new WishlistSource
            {
                OwnerUserId = Owner,
                SourceType = WishlistSourceType.YouTubePlaylist,
                YouTubePlaylistId = "PLcool",
                Name = "Cool music",
                AutoSync = true,
                CreatedAtUtc = DateTime.UtcNow,
            }));

        var added = await svc.SyncOnceAsync(full: false, CancellationToken.None);

        Assert.Equal(0, added);
        Assert.Empty(youTube.Reads);
    }

    [Fact]
    public async Task SyncOnce_FinishesAMembersOneTimeImportThatTheirQuotaCutShort_ThenLeavesItAlone()
    {
        var member = TestUsers.FriendId;
        var youTube = new MusicHoarder.Api.Tests.Import.FakeYouTubePlaylistReader();
        youTube.Playlists["PLonce"] = MusicHoarder.Api.Tests.Import.FakeYouTubePlaylistReader.Playlist("PLonce", "Once",
            new MusicHoarder.Api.Import.YouTubePlaylistEntry("aaaaaaaaaaa", "Artist - A", 200_000),
            new MusicHoarder.Api.Import.YouTubePlaylistEntry("bbbbbbbbbbb", "Artist - B", 200_000),
            new MusicHoarder.Api.Import.YouTubePlaylistEntry("ccccccccccc", "Artist - C", 200_000));
        var options = new MusicEnricherOptions
        {
            SourceDirectory = "/src",
            DestinationDirectory = "/dst",
            StorageMode = StorageMode.Hosted,
            MemberMaxOutstandingRequests = 2,
        };
        var (svc, db) = BuildService(new JobManager(), enableDownloads: false, autoDownload: false,
            liked: [], youTube: youTube, enricherOptions: options,
            seedExtra: ctx =>
            {
                ctx.Users.Add(MusicHoarder.Api.Tests.Persistence.DownloadOwnersTests.Account(
                    member, UserRole.Member, Capability.DownloadMusic));
                ctx.WishlistSources.Add(new WishlistSource
                {
                    OwnerUserId = member,
                    SourceType = WishlistSourceType.YouTubePlaylist,
                    YouTubePlaylistId = "PLonce",
                    Name = "Once",
                    AutoSync = false,
                    CreatedAtUtc = DateTime.UtcNow,
                });
            });
        var snapshot = new WishlistService(db, new FakeSpotifyApi(), new MusicHoarder.Api.Tests.Deezer.FakeDeezerCatalogService(),
            new MusicHoarder.Api.Tests.Discover.FakeSpotifyPlaylistArchive(), new MusicHoarder.Api.Tests.Deezer.FakeSpotifyIsrcResolver(),
            youTube, new MusicHoarder.Api.Tests.Import.FakeYouTubeMetadataResolver(),
            Microsoft.Extensions.Options.Options.Create(options), NullLogger<WishlistService>.Instance);
        var source = await db.WishlistSources.IgnoreQueryFilters().SingleAsync(s => s.OwnerUserId == member);
        Assert.Equal(1, (await snapshot.SyncSourceAsync(member, source, default)).LeftOut);

        await DownloadAllAsync(db);
        Assert.Equal(1, await svc.SyncOnceAsync(full: true, CancellationToken.None));
        Assert.Equal(3, await db.WishlistItems.IgnoreQueryFilters().CountAsync());

        var reads = youTube.Reads.Count;
        Assert.Equal(0, await svc.SyncOnceAsync(full: true, CancellationToken.None));
        Assert.Equal(reads, youTube.Reads.Count);
    }

    [Fact]
    public async Task SyncOnce_SlowSourceDoesNotBlockFastSource_AndKicksDownloadBeforeSlowSourceCompletes()
    {
        var jobManager = new JobManager();
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var youTube = new MusicHoarder.Api.Tests.Import.FakeYouTubePlaylistReader();
        youTube.Playlists["PLslow"] = MusicHoarder.Api.Tests.Import.FakeYouTubePlaylistReader.Playlist("PLslow", "Slow YouTube",
            new MusicHoarder.Api.Import.YouTubePlaylistEntry("slowvideo01", "Artist - Slow", 200_000));
        var youTubeVideos = new MusicHoarder.Api.Tests.Import.FakeYouTubeMetadataResolver
        {
            OnProbe = async _ =>
            {
                slowStarted.TrySetResult();
                await releaseSlow.Task.WaitAsync(TimeSpan.FromSeconds(10));
            },
        };

        var deezer = new MusicHoarder.Api.Tests.Deezer.FakeDeezerCatalogService();
        deezer.Playlists["pl-fast"] = new MusicHoarder.Api.Deezer.DeezerPlaylistSummary(
            "pl-fast", "Fast Deezer", null, null, 1, null, "chk-fast");
        deezer.PlaylistTracks["pl-fast"] =
            [new MusicHoarder.Api.Deezer.DeezerPlaylistTrack("dfast1", "Fast Song", "Artist", null, 200_000, null)];

        var (svc, db) = BuildService(
            jobManager,
            enableDownloads: true,
            autoDownload: true,
            liked: [],
            spotifyConnected: false,
            deezer: deezer,
            youTube: youTube,
            youTubeVideos: youTubeVideos,
            seedExtra: ctx =>
            {
                ctx.WishlistSources.AddRange(
                    new WishlistSource
                    {
                        OwnerUserId = Owner,
                        SourceType = WishlistSourceType.YouTubePlaylist,
                        YouTubePlaylistId = "PLslow",
                        Name = "Slow YouTube",
                        AutoSync = true,
                        CreatedAtUtc = DateTime.UtcNow,
                    },
                    new WishlistSource
                    {
                        OwnerUserId = Owner,
                        SourceType = WishlistSourceType.DeezerPlaylist,
                        DeezerPlaylistId = "pl-fast",
                        Name = "Fast Deezer",
                        AutoSync = true,
                        CreatedAtUtc = DateTime.UtcNow,
                    });
            });

        var sweepTask = svc.SyncOnceAsync(full: true, CancellationToken.None);

        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Wait for the fast Deezer source to persist its chunk and kick TryStartJob while the slow
        // YouTube source is still blocked on releaseSlow.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (jobManager.GetStepSnapshot(JobType.Download).Status != "Running" && DateTime.UtcNow < deadline)
            await Task.Delay(15);

        Assert.Equal("Running", jobManager.GetStepSnapshot(JobType.Download).Status);
        Assert.False(sweepTask.IsCompleted);
        Assert.Equal(1, await db.WishlistItems.IgnoreQueryFilters().CountAsync(w => w.DeezerTrackId == "dfast1"));

        releaseSlow.TrySetResult();
        var added = await sweepTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, added);
        Assert.Equal(2, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task SyncOnce_AnHttpTimeoutOfOneSource_DoesNotEndTheSweep()
    {
        var (svc, _) = BuildService(
            new JobManager(), enableDownloads: true, autoDownload: true, liked: [], spotifyTimesOut: true);

        // HttpClient reports its own timeout as a TaskCanceledException with nobody having cancelled.
        Assert.Equal(0, await svc.SyncOnceAsync(full: true, CancellationToken.None));
    }

    [Fact]
    public async Task SyncOnce_PropagatesSpotifyRateLimitException()
    {
        var jobManager = new JobManager();
        var (svc, _) = BuildService(
            jobManager,
            enableDownloads: true,
            autoDownload: true,
            liked: [],
            spotifyRateLimited: true);

        await Assert.ThrowsAsync<SpotifyRateLimitException>(() =>
            svc.SyncOnceAsync(full: true, CancellationToken.None));
    }

    private static async Task DownloadAllAsync(MusicHoarderDbContext db)
    {
        await db.WishlistItems.IgnoreQueryFilters().ForEachAsync(w => w.Status = WishlistItemStatus.Downloaded);
        await db.SaveChangesAsync();
    }

    private static (WishlistSyncBackgroundService Svc, MusicHoarderDbContext Db) BuildService(
        JobManager jobManager, bool enableDownloads, bool autoDownload, List<SpotifyTrackItem> liked,
        ICurrentUserAccessor? scopeUser = null, bool spotifyConnected = true,
        MusicHoarder.Api.Tests.Deezer.FakeDeezerCatalogService? deezer = null,
        Action<MusicHoarderDbContext>? seedExtra = null,
        MusicHoarder.Api.Tests.Import.FakeYouTubePlaylistReader? youTube = null,
        StorageMode storageMode = StorageMode.Folders,
        MusicEnricherOptions? enricherOptions = null,
        MusicHoarder.Api.Tests.Import.FakeYouTubeMetadataResolver? youTubeVideos = null,
        bool spotifyRateLimited = false,
        bool spotifyTimesOut = false)
    {
        enricherOptions ??= new MusicEnricherOptions
        {
            SourceDirectory = "/src",
            DestinationDirectory = "/dst",
            EnableWishlistDownloads = enableDownloads,
            StorageMode = storageMode,
        };
        var dbOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        // Seed an (optionally connected) Spotify settings row and an auto-synced Liked Songs source.
        using (var seed = new MusicHoarderDbContext(dbOptions))
        {
            if (spotifyConnected)
                seed.SpotifySettings.Add(new SpotifySettings
                {
                    OwnerUserId = Owner,
                    AccessToken = "access",
                    RefreshToken = "refresh",
                });
            seed.WishlistSources.Add(new WishlistSource
            {
                OwnerUserId = Owner,
                SourceType = WishlistSourceType.LikedSongs,
                Name = "Liked Songs",
                AutoSync = true,
                CreatedAtUtc = DateTime.UtcNow,
            });
            seedExtra?.Invoke(seed);
            seed.SaveChanges();
        }

        var api = new FakeSpotifyApi { LikedSongs = liked, ThrowRateLimit = spotifyRateLimited, TimesOut = spotifyTimesOut };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => scopeUser is null
            ? new MusicHoarderDbContext(dbOptions)
            : new MusicHoarderDbContext(dbOptions, scopeUser));
        services.AddSingleton<ISpotifyApiService>(api);
        services.AddSingleton<MusicHoarder.Api.Deezer.IDeezerCatalogService>(
            deezer ?? new MusicHoarder.Api.Tests.Deezer.FakeDeezerCatalogService());
        services.AddSingleton<MusicHoarder.Api.Discover.ISpotifyPlaylistArchive, MusicHoarder.Api.Tests.Discover.FakeSpotifyPlaylistArchive>();
        services.AddSingleton<ISpotifyIsrcResolver, MusicHoarder.Api.Tests.Deezer.FakeSpotifyIsrcResolver>();
        services.AddSingleton<MusicHoarder.Api.Import.IYouTubePlaylistReader>(
            youTube ?? new MusicHoarder.Api.Tests.Import.FakeYouTubePlaylistReader());
        services.AddSingleton<MusicHoarder.Api.Import.IYouTubeMetadataResolver>(
            youTubeVideos ?? new MusicHoarder.Api.Tests.Import.FakeYouTubeMetadataResolver());
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(enricherOptions));
        services.AddScoped<IWishlistService, WishlistService>();
        var provider = services.BuildServiceProvider();

        var svc = new WishlistSyncBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new TestOwnerLookupService(),
            jobManager,
            Microsoft.Extensions.Options.Options.Create(new SpotifyOptions()),
            Microsoft.Extensions.Options.Options.Create(enricherOptions),
            new StubRuntimeSettings(autoDownload),
            NullLogger<WishlistSyncBackgroundService>.Instance);

        return (svc, new MusicHoarderDbContext(dbOptions));
    }

    private static SpotifyTrackItem Track(string id, string title) =>
        new(id, title, "Artist", "Album", null, 200_000, DateTime.UtcNow, null);

    private sealed class StubRuntimeSettings(bool autoDownload) : IRuntimeSettingsService
    {
        private readonly EffectiveSettings _effective = new(
            EnableAcoustIdProvider: true,
            EnableMusicBrainzWebProvider: true,
            EnableSpotifyApiProvider: true,
            EnableTrackerProvider: true,
            EnableDeezerProvider: true,
            EnableAppleMusicProvider: true,
            QualityGradingEnabled: true,
            AutoDownloadWishlist: autoDownload,
            AlbumCompletionEnabled: false,
            ReleaseStagedSourcesEnabled: false,
            UpdatedAtUtc: null);

        public Task<EffectiveSettings> GetAsync(CancellationToken ct = default) => Task.FromResult(_effective);

        public Task<EffectiveSettings> UpdateAsync(RuntimeSettingsUpdate update, CancellationToken ct = default) =>
            Task.FromResult(_effective);
    }

    private sealed class FakeSpotifyApi : ISpotifyApiService
    {
        public Task<ISpotifyLibraryWriter> BindLibraryAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public List<SpotifyTrackItem> LikedSongs { get; set; } = [];
        public bool ThrowRateLimit { get; set; }
        public bool TimesOut { get; set; }

        public Task<SpotifyLikedSongsResponse> GetLikedSongsAsync(int offset = 0, int limit = 50, CancellationToken ct = default)
        {
            if (ThrowRateLimit)
                throw new SpotifyRateLimitException("rate limited");
            if (TimesOut)
                throw new TaskCanceledException("timeout", new TimeoutException());
            var page = LikedSongs.Skip(offset).Take(limit).ToList();
            return Task.FromResult(new SpotifyLikedSongsResponse(LikedSongs.Count, offset, limit, page));
        }

        public Task<SpotifyPlaylistsResponse> GetPlaylistsAsync(CancellationToken ct = default) =>
            Task.FromResult(new SpotifyPlaylistsResponse([]));

        public Task<SpotifyPlaylistTracksResponse> GetPlaylistTracksAsync(string playlistId, int offset = 0, int limit = 50, CancellationToken ct = default) =>
            Task.FromResult(new SpotifyPlaylistTracksResponse(0, offset, limit, []));

        public Task<SpotifyPlaylistLookupResult> GetPlaylistAsync(string playlistId, CancellationToken ct = default) =>
            Task.FromResult(new SpotifyPlaylistLookupResult(false, null, true, "not found"));
    }
}
