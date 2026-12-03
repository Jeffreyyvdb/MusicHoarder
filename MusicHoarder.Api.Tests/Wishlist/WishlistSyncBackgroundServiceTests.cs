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

    private static (WishlistSyncBackgroundService Svc, MusicHoarderDbContext Db) BuildService(
        JobManager jobManager, bool enableDownloads, bool autoDownload, List<SpotifyTrackItem> liked,
        ICurrentUserAccessor? scopeUser = null, bool spotifyConnected = true,
        MusicHoarder.Api.Tests.Deezer.FakeDeezerCatalogService? deezer = null,
        Action<MusicHoarderDbContext>? seedExtra = null,
        MusicHoarder.Api.Tests.Import.FakeYouTubePlaylistReader? youTube = null)
    {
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

        var api = new FakeSpotifyApi { LikedSongs = liked };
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
        services.AddSingleton<MusicHoarder.Api.Import.IYouTubeMetadataResolver, MusicHoarder.Api.Tests.Import.FakeYouTubeMetadataResolver>();
        services.AddScoped<IWishlistService, WishlistService>();
        var provider = services.BuildServiceProvider();

        var svc = new WishlistSyncBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new TestOwnerLookupService(),
            jobManager,
            Microsoft.Extensions.Options.Options.Create(new SpotifyOptions()),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "/src",
                DestinationDirectory = "/dst",
                EnableWishlistDownloads = enableDownloads,
            }),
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
        public Task<string> GetCurrentUserIdAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<bool>> AreTracksSavedAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SaveTracksAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RemoveSavedTracksAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default) => throw new NotSupportedException();

        public List<SpotifyTrackItem> LikedSongs { get; set; } = [];

        public Task<SpotifyLikedSongsResponse> GetLikedSongsAsync(int offset = 0, int limit = 50, CancellationToken ct = default)
        {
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
