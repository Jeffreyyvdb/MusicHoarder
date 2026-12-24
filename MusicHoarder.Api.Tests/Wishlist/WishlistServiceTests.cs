using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Import;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Discover;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Deezer;
using MusicHoarder.Api.Tests.Discover;
using MusicHoarder.Api.Tests.Import;
using MusicHoarder.Api.Tests.Persistence;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Tests.Wishlist;

public class WishlistServiceTests
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;

    [Fact]
    public async Task AddSource_LikedSongs_CreatesSourceAndSnapshotsTracks()
    {
        await using var db = CreateDbContext();
        var api = new FakeSpotifyApi
        {
            LikedSongs = [Track("a", "Song A"), Track("b", "Song B")],
        };
        var service = CreateService(db, api);

        var result = await service.SyncSourceAsync(
            Owner, await service.CreateOrUpdateSourceAsync(Owner, WishlistSourceType.LikedSongs, null, autoSync: true, default), default);

        Assert.Equal(2, result.Added);
        var source = await db.WishlistSources.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(WishlistSourceType.LikedSongs, source.SourceType);
        Assert.Null(source.SpotifyPlaylistId);
        Assert.True(source.AutoSync);
        Assert.NotNull(source.LastSyncedAtUtc);
        Assert.Equal(2, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
        Assert.All(await db.WishlistItems.IgnoreQueryFilters().ToListAsync(),
            i => Assert.Equal(WishlistItemStatus.Pending, i.Status));
    }

    [Fact]
    public async Task AddSource_Playlist_RequiresPlaylistId()
    {
        await using var db = CreateDbContext();
        var service = CreateService(db, new FakeSpotifyApi());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateOrUpdateSourceAsync(Owner, WishlistSourceType.Playlist, null, false, default));
    }

    [Fact]
    public async Task SyncSource_DedupesAgainstExistingWishlistItems()
    {
        await using var db = CreateDbContext();
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = Owner,
            SpotifyTrackId = "a",
            Title = "Song A",
            Artist = "Artist",
            Status = WishlistItemStatus.Downloaded, // already acquired
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        var source = new WishlistSource
        {
            OwnerUserId = Owner,
            SourceType = WishlistSourceType.LikedSongs,
            Name = "Liked Songs",
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();

        var api = new FakeSpotifyApi { LikedSongs = [Track("a", "Song A"), Track("c", "Song C")] };
        var service = CreateService(db, api);

        var result = await service.SyncSourceAsync(Owner, source, default);

        Assert.Equal(1, result.Added);          // only "c" is new
        Assert.Equal(1, result.AlreadyPresent);  // "a" already on the wishlist
        Assert.Equal(2, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
        // The pre-existing acquired item is untouched.
        var existing = await db.WishlistItems.IgnoreQueryFilters().FirstAsync(i => i.SpotifyTrackId == "a");
        Assert.Equal(WishlistItemStatus.Downloaded, existing.Status);
    }

    [Fact]
    public async Task SyncSource_DedupesDuplicatesWithinSameFetch()
    {
        await using var db = CreateDbContext();
        var source = new WishlistSource
        {
            OwnerUserId = Owner,
            SourceType = WishlistSourceType.LikedSongs,
            Name = "Liked Songs",
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();

        var api = new FakeSpotifyApi { LikedSongs = [Track("a", "Song A"), Track("a", "Song A again")] };
        var service = CreateService(db, api);

        var result = await service.SyncSourceAsync(Owner, source, default);

        Assert.Equal(1, result.Added);
        Assert.Equal(1, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task SyncSource_CarriesIsrcOntoItems()
    {
        await using var db = CreateDbContext();
        var source = new WishlistSource
        {
            OwnerUserId = Owner,
            SourceType = WishlistSourceType.LikedSongs,
            Name = "Liked Songs",
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();

        var api = new FakeSpotifyApi { LikedSongs = [Track("a", "Song A", isrc: "USRC12345678")] };
        var service = CreateService(db, api);

        await service.SyncSourceAsync(Owner, source, default);

        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("USRC12345678", item.Isrc);
    }

    [Fact]
    public async Task SyncSource_FastPoll_StopsAfterMaxPages()
    {
        await using var db = CreateDbContext();
        var source = new WishlistSource
        {
            OwnerUserId = Owner,
            SourceType = WishlistSourceType.LikedSongs,
            Name = "Liked Songs",
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();

        // 150 liked songs = 3 Spotify pages of 50; a 2-page fast poll must take only the newest 100.
        var liked = Enumerable.Range(0, 150).Select(i => Track($"t{i}", $"Song {i}")).ToList();
        var api = new FakeSpotifyApi { LikedSongs = liked };
        var service = CreateService(db, api);

        var result = await service.SyncSourceAsync(Owner, source, default, maxPages: 2);

        Assert.Equal(100, result.Added);
        Assert.Equal(100, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task SyncSource_DeezerPlaylist_InsertsPendingItemsWithMetadataAndResolvedSpotifyId()
    {
        await using var db = CreateDbContext();
        var source = new WishlistSource
        {
            OwnerUserId = Owner,
            SourceType = WishlistSourceType.DeezerPlaylist,
            DeezerPlaylistId = "pl1",
            Name = "RapCaviar",
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();

        var deezer = new FakeDeezerCatalogService();
        deezer.Playlists["pl1"] = new DeezerPlaylistSummary("pl1", "RapCaviar", "hot", "cover", 2, "Deezer", "chk-1");
        deezer.PlaylistTracks["pl1"] =
        [
            new DeezerPlaylistTrack("d1", "Song One", "Artist A", "Album A", 200_000, "cov1"),
            new DeezerPlaylistTrack("d2", "Song Two", "Artist B", "Album B", 180_000, "cov2"),
        ];
        deezer.TracksById["d1"] = DeezerDetail("d1", "USAA11111111");
        deezer.TracksById["d2"] = DeezerDetail("d2", "USBB22222222");
        var resolver = new FakeSpotifyIsrcResolver();
        resolver.ByIsrc["USAA11111111"] = "sp-1"; // d1 resolves to a Spotify id; d2 does not.

        var service = CreateService(db, new FakeSpotifyApi(), deezer, resolver);
        var result = await service.SyncSourceAsync(Owner, source, default);

        Assert.Equal(2, result.Added);
        var items = await db.WishlistItems.IgnoreQueryFilters().OrderBy(i => i.DeezerTrackId).ToListAsync();
        Assert.Equal(2, items.Count);

        Assert.Equal("d1", items[0].DeezerTrackId);
        Assert.Equal("sp-1", items[0].SpotifyTrackId);
        Assert.Equal("Song One", items[0].Title);
        Assert.Equal("Artist A", items[0].Artist);
        Assert.Equal("Album A", items[0].Album);
        Assert.Equal("USAA11111111", items[0].Isrc);
        Assert.Equal(200_000, items[0].DurationMs);
        Assert.Equal("cov1", items[0].AlbumArt);
        Assert.Equal(WishlistItemStatus.Pending, items[0].Status);

        Assert.Equal("d2", items[1].DeezerTrackId);
        Assert.Null(items[1].SpotifyTrackId); // no Spotify match → null id, item still inserted

        // The stored checksum lets the next sync skip an unchanged playlist.
        var reloaded = await db.WishlistSources.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("chk-1", reloaded.RemoteChecksum);
        Assert.NotNull(reloaded.LastSyncedAtUtc);
    }

    [Fact]
    public async Task SyncSource_DeezerPlaylist_UnchangedChecksum_SkipsPaging()
    {
        await using var db = CreateDbContext();
        var source = new WishlistSource
        {
            OwnerUserId = Owner,
            SourceType = WishlistSourceType.DeezerPlaylist,
            DeezerPlaylistId = "pl1",
            Name = "RapCaviar",
            RemoteChecksum = "chk-1",
            TracksRecordedAtUtc = DateTime.UtcNow,
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();

        var deezer = new FakeDeezerCatalogService();
        deezer.Playlists["pl1"] = new DeezerPlaylistSummary("pl1", "RapCaviar", null, null, 1, null, "chk-1");
        deezer.PlaylistTracks["pl1"] = [new DeezerPlaylistTrack("d1", "Song One", "Artist A", null, 200_000, null)];

        var service = CreateService(db, new FakeSpotifyApi(), deezer);
        var result = await service.SyncSourceAsync(Owner, source, default);

        Assert.Equal(0, result.Added);
        Assert.Equal(0, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task SyncSource_DeezerPlaylist_DedupesByDeezerTrackId()
    {
        await using var db = CreateDbContext();
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = Owner,
            DeezerTrackId = "d1",
            Title = "Song One",
            Artist = "Artist A",
            Status = WishlistItemStatus.Downloaded,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        var source = new WishlistSource
        {
            OwnerUserId = Owner,
            SourceType = WishlistSourceType.DeezerPlaylist,
            DeezerPlaylistId = "pl1",
            Name = "RapCaviar",
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();

        var deezer = new FakeDeezerCatalogService();
        deezer.Playlists["pl1"] = new DeezerPlaylistSummary("pl1", "RapCaviar", null, null, 2, null, "chk-2");
        deezer.PlaylistTracks["pl1"] =
        [
            new DeezerPlaylistTrack("d1", "Song One", "Artist A", null, 200_000, null),
            new DeezerPlaylistTrack("d2", "Song Two", "Artist B", null, 180_000, null),
        ];
        deezer.TracksById["d2"] = DeezerDetail("d2", null);

        var service = CreateService(db, new FakeSpotifyApi(), deezer);
        var result = await service.SyncSourceAsync(Owner, source, default);

        Assert.Equal(1, result.Added);          // only "d2" is new
        Assert.Equal(1, result.AlreadyPresent);  // "d1" already present
        Assert.Equal(2, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task SyncSource_DeezerPlaylist_DedupesByResolvedSpotifyId()
    {
        await using var db = CreateDbContext();
        // A Spotify-sourced item already on the wishlist under id "sp-1".
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = Owner,
            SpotifyTrackId = "sp-1",
            Title = "Song One",
            Artist = "Artist A",
            Status = WishlistItemStatus.Downloaded,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        var source = new WishlistSource
        {
            OwnerUserId = Owner,
            SourceType = WishlistSourceType.DeezerPlaylist,
            DeezerPlaylistId = "pl1",
            Name = "RapCaviar",
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();

        var deezer = new FakeDeezerCatalogService();
        deezer.Playlists["pl1"] = new DeezerPlaylistSummary("pl1", "RapCaviar", null, null, 1, null, "chk-3");
        deezer.PlaylistTracks["pl1"] = [new DeezerPlaylistTrack("d1", "Song One", "Artist A", null, 200_000, null)];
        deezer.TracksById["d1"] = DeezerDetail("d1", "USAA11111111");
        var resolver = new FakeSpotifyIsrcResolver();
        resolver.ByIsrc["USAA11111111"] = "sp-1"; // resolves to the id already present

        var service = CreateService(db, new FakeSpotifyApi(), deezer, resolver);
        var result = await service.SyncSourceAsync(Owner, source, default);

        Assert.Equal(0, result.Added);
        Assert.Equal(1, result.AlreadyPresent);
        Assert.Equal(1, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task SyncSource_DeezerPlaylist_IncompleteFetch_InsertsItemsButLeavesChecksumUnsetSoNextSyncRetries()
    {
        await using var db = CreateDbContext();
        var source = new WishlistSource
        {
            OwnerUserId = Owner,
            SourceType = WishlistSourceType.DeezerPlaylist,
            DeezerPlaylistId = "pl1",
            Name = "RapCaviar",
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();

        // A page fetch failed mid-run: only the first track was paged and the fetch is flagged incomplete.
        var deezer = new FakeDeezerCatalogService();
        deezer.Playlists["pl1"] = new DeezerPlaylistSummary("pl1", "RapCaviar", null, null, 2, null, "chk-1");
        deezer.PlaylistTracks["pl1"] = [new DeezerPlaylistTrack("d1", "Song One", "Artist A", null, 200_000, null)];
        deezer.TracksById["d1"] = DeezerDetail("d1", null);
        deezer.IncompletePlaylistTracks.Add("pl1");

        var service = CreateService(db, new FakeSpotifyApi(), deezer);
        var first = await service.SyncSourceAsync(Owner, source, default);

        // The paged item is persisted, but the checksum is NOT advanced (an incomplete fetch must not
        // let the skip-if-unchanged path permanently hide the never-fetched tail).
        Assert.Equal(1, first.Added);
        Assert.Equal(1, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
        var afterFirst = await db.WishlistSources.IgnoreQueryFilters().SingleAsync();
        Assert.Null(afterFirst.RemoteChecksum);
        Assert.NotNull(afterFirst.LastSyncedAtUtc);

        // Next sync: the fetch now completes with the full tracklist. Because the checksum was never
        // stored, the sync re-runs (rather than checksum-skipping) and picks up the missing track.
        deezer.PlaylistTracks["pl1"] =
        [
            new DeezerPlaylistTrack("d1", "Song One", "Artist A", null, 200_000, null),
            new DeezerPlaylistTrack("d2", "Song Two", "Artist B", null, 180_000, null),
        ];
        deezer.TracksById["d2"] = DeezerDetail("d2", null);
        deezer.IncompletePlaylistTracks.Clear();

        var second = await service.SyncSourceAsync(Owner, afterFirst, default);

        Assert.Equal(1, second.Added);          // the previously-missing "d2"
        Assert.Equal(1, second.AlreadyPresent);  // "d1" already present
        Assert.Equal(2, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
        var afterSecond = await db.WishlistSources.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("chk-1", afterSecond.RemoteChecksum); // now advanced on the complete fetch
    }

    [Fact]
    public async Task SyncSource_SpotifyPlaylist_RefreshesNameAndCover()
    {
        await using var db = CreateDbContext();
        var source = new WishlistSource
        {
            OwnerUserId = Owner,
            SourceType = WishlistSourceType.Playlist,
            SpotifyPlaylistId = "sp1",
            Name = "Old name",
            ImageUrl = "https://mosaic.scdn.co/old",
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();

        var api = new FakeSpotifyApi
        {
            PlaylistTracks = [Track("a", "Song A")],
            Playlists = [new SpotifyPlaylistItem("sp1", "New name", null, "https://mosaic.scdn.co/new", 1, "me")],
        };
        await CreateService(db, api).SyncSourceAsync(Owner, source, default);

        var stored = await db.WishlistSources.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("New name", stored.Name);
        Assert.Equal("https://mosaic.scdn.co/new", stored.ImageUrl);
    }

    [Fact]
    public async Task SyncSource_SpotifyPlaylist_KeepsNameAndCoverWhenSpotifyCannotDescribeIt()
    {
        await using var db = CreateDbContext();
        var source = new WishlistSource
        {
            OwnerUserId = Owner,
            SourceType = WishlistSourceType.Playlist,
            SpotifyPlaylistId = "sp1",
            Name = "Kept name",
            ImageUrl = "https://mosaic.scdn.co/kept",
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();

        var api = new FakeSpotifyApi { PlaylistTracks = [Track("a", "Song A")] };
        await CreateService(db, api).SyncSourceAsync(Owner, source, default);

        var stored = await db.WishlistSources.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("Kept name", stored.Name);
        Assert.Equal("https://mosaic.scdn.co/kept", stored.ImageUrl);
    }

    [Fact]
    public async Task SyncSource_SpotifyPlaylist_AFailedCoverLookupStillCompletesTheSync()
    {
        await using var db = CreateDbContext();
        var source = new WishlistSource
        {
            OwnerUserId = Owner,
            SourceType = WishlistSourceType.Playlist,
            SpotifyPlaylistId = "sp1",
            Name = "Kept name",
            ImageUrl = "https://mosaic.scdn.co/kept",
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();

        var api = new FakeSpotifyApi { PlaylistTracks = [Track("a", "Song A")], PlaylistLookupFails = true };
        var result = await CreateService(db, api).SyncSourceAsync(Owner, source, default);

        Assert.Equal(1, result.Added);
        var stored = await db.WishlistSources.IgnoreQueryFilters().SingleAsync();
        Assert.NotNull(stored.LastSyncedAtUtc);
        Assert.Equal("https://mosaic.scdn.co/kept", stored.ImageUrl);
    }

    [Fact]
    public async Task SyncSource_DeezerPlaylist_UnchangedChecksum_StillRefreshesNameAndCover()
    {
        await using var db = CreateDbContext();
        var source = new WishlistSource
        {
            OwnerUserId = Owner,
            SourceType = WishlistSourceType.DeezerPlaylist,
            DeezerPlaylistId = "pl1",
            Name = "Old name",
            ImageUrl = "old-cover",
            RemoteChecksum = "chk-1",
            TracksRecordedAtUtc = DateTime.UtcNow,
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();

        var deezer = new FakeDeezerCatalogService();
        deezer.Playlists["pl1"] = new DeezerPlaylistSummary("pl1", "New name", null, "new-cover", 1, null, "chk-1");

        await CreateService(db, new FakeSpotifyApi(), deezer).SyncSourceAsync(Owner, source, default);

        var stored = await db.WishlistSources.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("New name", stored.Name);
        Assert.Equal("new-cover", stored.ImageUrl);
    }

    [Fact]
    public async Task CreateOrUpdateSource_DeezerPlaylist_ResolvesNameAndCoverFromDeezer()
    {
        await using var db = CreateDbContext();
        var deezer = new FakeDeezerCatalogService();
        deezer.Playlists["pl1"] = new DeezerPlaylistSummary("pl1", "RapCaviar", "desc", "cover-url", 50, "Deezer", "chk");

        var service = CreateService(db, new FakeSpotifyApi(), deezer);
        var source = await service.CreateOrUpdateSourceAsync(Owner, WishlistSourceType.DeezerPlaylist, "pl1", autoSync: true, default);

        Assert.Equal("RapCaviar", source.Name);
        Assert.Equal("cover-url", source.ImageUrl);
        Assert.Equal("pl1", source.DeezerPlaylistId);
        Assert.Null(source.SpotifyPlaylistId);
    }

    [Fact]
    public async Task CreateOrUpdateSource_DeezerPlaylist_RequiresDeezerPlaylistId()
    {
        await using var db = CreateDbContext();
        var service = CreateService(db, new FakeSpotifyApi());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateOrUpdateSourceAsync(Owner, WishlistSourceType.DeezerPlaylist, null, false, default));
    }

    // ── YouTube playlists ────────────────────────────────────────────────────────

    private const string YouTubeListId = "PLexampleCoolMusic";

    [Fact]
    public async Task SyncSource_YouTubePlaylist_QueuesEachVideoWithItsAudioAndMusicVideo()
    {
        await using var db = CreateDbContext();
        var source = await AddYouTubeSourceAsync(db);
        var reader = new FakeYouTubePlaylistReader();
        reader.Playlists[YouTubeListId] = FakeYouTubePlaylistReader.Playlist(YouTubeListId, "Cool music",
            new YouTubePlaylistEntry("ZJzr2Dsputk", "Kendrick Lamar - Alright (Official Music Video)", 415_000));
        var videos = new FakeYouTubeMetadataResolver();
        videos.Videos["https://www.youtube.com/watch?v=ZJzr2Dsputk"] = new YouTubeProbeResult(
            "Alright (Official Music Video)", "Kendrick Lamar", "To Pimp a Butterfly", 412_000,
            "https://i.ytimg.com/vi/ZJzr2Dsputk/maxresdefault.jpg");
        var service = CreateService(db, new FakeSpotifyApi(), youTubePlaylists: reader, youTubeVideos: videos);

        var result = await service.SyncSourceAsync(Owner, source, default);

        Assert.Equal(1, result.Added);
        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(source.Id, item.WishlistSourceId);
        Assert.Equal("ZJzr2Dsputk", item.YouTubeVideoId);
        // The exact video, not a search: yt-dlp downloads this URL.
        Assert.Equal("https://www.youtube.com/watch?v=ZJzr2Dsputk", item.SourceUrl);
        Assert.Null(item.SpotifyTrackId);
        // The clip is why it is on the list, whatever the server's music-video default.
        Assert.True(item.DownloadMusicVideo);
        // Upload noise is stripped from the title the downloader stamps.
        Assert.Equal("Alright", item.Title);
        Assert.Equal("Kendrick Lamar", item.Artist);
        Assert.Equal("To Pimp a Butterfly", item.Album);
        Assert.Equal(412_000, item.DurationMs);
        Assert.Equal("https://i.ytimg.com/vi/ZJzr2Dsputk/maxresdefault.jpg", item.AlbumArt);
        Assert.Null(item.SpotifyAddedAtUtc);
        Assert.Equal(WishlistItemStatus.Pending, item.Status);
    }

    [Fact]
    public async Task SyncSource_YouTubePlaylist_ProbesOnlyNewVideosAndSkipsOnesAlreadyWishlisted()
    {
        await using var db = CreateDbContext();
        var now = DateTime.UtcNow;
        db.WishlistItems.AddRange(
            // Queued by an earlier sync of this playlist.
            new WishlistItem
            {
                OwnerUserId = Owner, YouTubeVideoId = "aaaaaaaaaaa", SourceUrl = "https://www.youtube.com/watch?v=aaaaaaaaaaa",
                Title = "A", Artist = "X", Status = WishlistItemStatus.Downloaded, CreatedAtUtc = now, UpdatedAtUtc = now,
            },
            // Pasted by hand before the video-id column existed: the id is only in the URL.
            new WishlistItem
            {
                OwnerUserId = Owner, SourceUrl = "https://www.youtube.com/watch?v=bbbbbbbbbbb",
                Title = "B", Artist = "X", Status = WishlistItemStatus.Downloaded, CreatedAtUtc = now, UpdatedAtUtc = now,
            });
        var source = await AddYouTubeSourceAsync(db);
        var reader = new FakeYouTubePlaylistReader();
        reader.Playlists[YouTubeListId] = FakeYouTubePlaylistReader.Playlist(YouTubeListId, "Cool music",
            new YouTubePlaylistEntry("aaaaaaaaaaa", "X - A", 200_000),
            new YouTubePlaylistEntry("bbbbbbbbbbb", "X - B", 200_000),
            new YouTubePlaylistEntry("ccccccccccc", "X - C", 200_000),
            new YouTubePlaylistEntry("ccccccccccc", "X - C", 200_000)); // listed twice
        var videos = new FakeYouTubeMetadataResolver();
        var service = CreateService(db, new FakeSpotifyApi(), youTubePlaylists: reader, youTubeVideos: videos);

        var result = await service.SyncSourceAsync(Owner, source, default);

        Assert.Equal(1, result.Added);
        Assert.Equal(3, result.AlreadyPresent);
        Assert.Equal(["https://www.youtube.com/watch?v=ccccccccccc"], videos.Probes);
        Assert.Equal(3, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task SyncSource_YouTubePlaylist_SkipsAVideoAnotherSyncStoredMeanwhile()
    {
        // A first snapshot is slow (batched probes per chunk), so the periodic sweep can reach the same
        // playlist while it runs. Whatever the other run stores in the meantime is caught by the next
        // chunk's batched pre-probe query and is neither probed again nor added twice.
        var dbName = Guid.NewGuid().ToString("N");
        await using var db = CreateDbContext(dbName);
        var source = await AddYouTubeSourceAsync(db);
        var chunkOneEntries = Enumerable.Range(0, WishlistService.YouTubeChunkSize)
            .Select(i => new YouTubePlaylistEntry($"aaaaaaaaa{i:D2}", $"X - A{i}", 200_000))
            .ToList();
        var laterEntry = new YouTubePlaylistEntry("bbbbbbbbbbb", "X - B", 200_000);
        var reader = new FakeYouTubePlaylistReader();
        reader.Playlists[YouTubeListId] = FakeYouTubePlaylistReader.Playlist(YouTubeListId, "Cool music",
            [.. chunkOneEntries, laterEntry]);
        var videos = new FakeYouTubeMetadataResolver
        {
            // While this run probes chunk 1's first video, the other run stores chunk 2's video B.
            OnProbe = async url =>
            {
                if (!url.EndsWith("aaaaaaaaa00", StringComparison.Ordinal)) return;
                await using var other = CreateDbContext(dbName);
                other.WishlistItems.Add(new WishlistItem
                {
                    OwnerUserId = Owner, WishlistSourceId = source.Id, YouTubeVideoId = "bbbbbbbbbbb",
                    SourceUrl = "https://www.youtube.com/watch?v=bbbbbbbbbbb", Title = "B", Artist = "X",
                    Status = WishlistItemStatus.Pending, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
                });
                await other.SaveChangesAsync();
            },
        };
        var service = CreateService(db, new FakeSpotifyApi(), youTubePlaylists: reader, youTubeVideos: videos);

        var result = await service.SyncSourceAsync(Owner, source, default);

        Assert.Equal(WishlistService.YouTubeChunkSize, result.Added);
        Assert.Equal(1, result.AlreadyPresent);
        Assert.DoesNotContain("https://www.youtube.com/watch?v=bbbbbbbbbbb", videos.Probes);
        Assert.Equal(WishlistService.YouTubeChunkSize, videos.Probes.Count);
        Assert.Equal(1, await db.WishlistItems.IgnoreQueryFilters().CountAsync(w => w.YouTubeVideoId == "bbbbbbbbbbb"));
    }

    [Fact]
    public async Task SyncSource_YouTubePlaylist_FallsBackToTheListedTitleWhenTheProbeFails()
    {
        await using var db = CreateDbContext();
        var source = await AddYouTubeSourceAsync(db);
        var reader = new FakeYouTubePlaylistReader();
        reader.Playlists[YouTubeListId] = FakeYouTubePlaylistReader.Playlist(YouTubeListId, "Cool music",
            new YouTubePlaylistEntry("ZJzr2Dsputk", "Kendrick Lamar - Alright [Official Video]", 415_000));
        // No probe answer: the resolver reports the video as unreadable.
        var service = CreateService(db, new FakeSpotifyApi(), youTubePlaylists: reader, youTubeVideos: new FakeYouTubeMetadataResolver());

        await service.SyncSourceAsync(Owner, source, default);

        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("Kendrick Lamar", item.Artist);
        Assert.Equal("Alright", item.Title);
        Assert.Null(item.Album);
        Assert.Equal(415_000, item.DurationMs);
        Assert.Equal("https://i.ytimg.com/vi/ZJzr2Dsputk/hqdefault.jpg", item.AlbumArt);
    }

    [Fact]
    public async Task SyncSource_YouTubePlaylist_ThatCannotBeReadAddsNothingAndSaysWhy()
    {
        await using var db = CreateDbContext();
        var source = await AddYouTubeSourceAsync(db);
        var reader = new FakeYouTubePlaylistReader { FailWith = "That playlist does not exist, or it is private." };
        var service = CreateService(db, new FakeSpotifyApi(), youTubePlaylists: reader);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SyncSourceAsync(Owner, source, default));

        Assert.Contains("private", ex.Message);
        Assert.Empty(await db.WishlistItems.IgnoreQueryFilters().ToListAsync());
        Assert.Null(source.LastSyncedAtUtc);
    }

    [Fact]
    public async Task SyncSource_YouTubePlaylist_TakesTheNameYouTubeGivesIt()
    {
        await using var db = CreateDbContext();
        var source = await AddYouTubeSourceAsync(db, name: YouTubeListId); // created while YouTube was unreadable
        var reader = new FakeYouTubePlaylistReader();
        reader.Playlists[YouTubeListId] = FakeYouTubePlaylistReader.Playlist(YouTubeListId, "Cool music");
        var service = CreateService(db, new FakeSpotifyApi(), youTubePlaylists: reader);

        await service.SyncSourceAsync(Owner, source, default);

        Assert.Equal("Cool music", source.Name);
        Assert.Equal($"https://i.ytimg.com/pl/{YouTubeListId}.jpg", source.ImageUrl);
        Assert.NotNull(source.LastSyncedAtUtc);
    }

    [Fact]
    public async Task CreateOrUpdateSource_YouTubePlaylist_StoresTheListIdAndReadsOnlyThePreview()
    {
        await using var db = CreateDbContext();
        var reader = new FakeYouTubePlaylistReader();
        reader.Playlists[YouTubeListId] = FakeYouTubePlaylistReader.Playlist(YouTubeListId, "Cool music",
            new YouTubePlaylistEntry("aaaaaaaaaaa", "X - A", 200_000),
            new YouTubePlaylistEntry("bbbbbbbbbbb", "X - B", 200_000));
        var service = CreateService(db, new FakeSpotifyApi(), youTubePlaylists: reader);

        var source = await service.CreateOrUpdateSourceAsync(Owner, WishlistSourceType.YouTubePlaylist, YouTubeListId, autoSync: true, default);

        Assert.Equal(YouTubeListId, source.YouTubePlaylistId);
        Assert.Null(source.SpotifyPlaylistId);
        Assert.Null(source.DeezerPlaylistId);
        Assert.Equal("Cool music", source.Name);
        Assert.False(source.NeedsSpotify);
        // Naming the source reads one page, not the whole playlist.
        Assert.Equal([(YouTubeListId, (int?)1)], reader.Reads);
        Assert.Empty(await db.WishlistItems.IgnoreQueryFilters().ToListAsync());

        // Adding the same playlist again updates that row instead of creating a second one.
        await service.CreateOrUpdateSourceAsync(Owner, WishlistSourceType.YouTubePlaylist, YouTubeListId, autoSync: false, default);
        var only = await db.WishlistSources.IgnoreQueryFilters().SingleAsync();
        Assert.False(only.AutoSync);
    }

    [Fact]
    public async Task CreateOrUpdateSource_YouTubePlaylist_RequiresAListId()
    {
        await using var db = CreateDbContext();
        var service = CreateService(db, new FakeSpotifyApi());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateOrUpdateSourceAsync(Owner, WishlistSourceType.YouTubePlaylist, " ", false, default));
    }

    // --- The source's own tracklist (for its playlist) ------------------------------------------

    [Fact]
    public async Task SyncSource_Playlist_RecordsItsTracksInOrder_IncludingOnesAnotherSourceWishlistedFirst()
    {
        // Items are deduplicated across sources: "a" is Liked Songs' item. The playlist must still
        // list it, in its own place — which is why the tracklist is recorded separately.
        await using var db = CreateDbContext();
        var liked = new WishlistItem
        {
            OwnerUserId = Owner,
            SpotifyTrackId = "a",
            Title = "Song A",
            Artist = "Artist",
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistItems.Add(liked);
        var source = new WishlistSource
        {
            OwnerUserId = Owner,
            SourceType = WishlistSourceType.Playlist,
            SpotifyPlaylistId = "pl",
            Name = "Road trip",
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();

        var api = new FakeSpotifyApi { PlaylistTracks = [Track("c", "Song C"), Track("a", "Song A"), Track("b", "Song B"), Track("c", "Song C")] };
        await CreateService(db, api).SyncSourceAsync(Owner, source, default);

        Assert.Equal(["c", "a", "b"], await RecordedSpotifyIdsAsync(db, source.Id));
        Assert.NotNull(source.TracksRecordedAtUtc);
        var tracks = await db.WishlistSourceTracks.IgnoreQueryFilters().Where(t => t.WishlistSourceId == source.Id).ToListAsync();
        Assert.Contains(tracks, t => t.WishlistItemId == liked.Id);
    }

    [Fact]
    public async Task SyncSource_Playlist_FollowsTheRemoteListWhenTracksMoveOrLeave()
    {
        await using var db = CreateDbContext();
        var source = new WishlistSource
        {
            OwnerUserId = Owner,
            SourceType = WishlistSourceType.Playlist,
            SpotifyPlaylistId = "pl",
            Name = "Road trip",
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();
        var api = new FakeSpotifyApi { PlaylistTracks = [Track("a", "A"), Track("b", "B"), Track("c", "C")] };
        var service = CreateService(db, api);
        await service.SyncSourceAsync(Owner, source, default);
        var firstRecorded = source.TracksRecordedAtUtc;

        api.PlaylistTracks = [Track("c", "C"), Track("a", "A")];
        await service.SyncSourceAsync(Owner, source, default);

        Assert.Equal(["c", "a"], await RecordedSpotifyIdsAsync(db, source.Id));
        // Written once: the library lists read it, so a write on every read would invalidate them.
        Assert.Equal(firstRecorded, source.TracksRecordedAtUtc);
        // The wishlist itself stays append-only: "b" left the playlist, not the wishlist.
        Assert.Equal(3, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task SyncSource_Playlist_ReadsPastAPageOfUnavailableTracks()
    {
        // A full page of entries with no id parses to nothing, but the list goes on after it. Stopping
        // there would record a prefix as the whole playlist, and "b" would read as removed from it.
        await using var db = CreateDbContext();
        var source = new WishlistSource
        {
            OwnerUserId = Owner,
            SourceType = WishlistSourceType.Playlist,
            SpotifyPlaylistId = "pl",
            Name = "Road trip",
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();
        var unavailable = Enumerable.Range(0, 50).Select(i => Track("", $"Gone {i}"));
        var api = new FakeSpotifyApi { PlaylistTracks = [Track("a", "A"), .. unavailable, Track("b", "B")] };

        await CreateService(db, api).SyncSourceAsync(Owner, source, default);

        Assert.Equal(["a", "b"], await RecordedSpotifyIdsAsync(db, source.Id));
    }

    [Fact]
    public async Task SyncSource_FastPoll_DoesNotRecordAPartialTracklist()
    {
        await using var db = CreateDbContext();
        var source = new WishlistSource
        {
            OwnerUserId = Owner,
            SourceType = WishlistSourceType.LikedSongs,
            Name = "Liked Songs",
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();
        var api = new FakeSpotifyApi { LikedSongs = Enumerable.Range(0, 60).Select(i => Track($"t{i}", $"T{i}")).ToList() };

        await CreateService(db, api).SyncSourceAsync(Owner, source, default, maxPages: 1);

        Assert.Null(source.TracksRecordedAtUtc);
        Assert.Empty(await db.WishlistSourceTracks.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task SyncSource_DeezerPlaylist_UnchangedChecksum_StillReadsOnceToRecordTheTracklist()
    {
        // A source synced before tracklists were recorded has a checksum but no tracklist; skipping
        // it would leave its playlist on the fallback forever.
        await using var db = CreateDbContext();
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = Owner,
            DeezerTrackId = "d1",
            Title = "Song One",
            Artist = "Artist A",
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        var source = new WishlistSource
        {
            OwnerUserId = Owner,
            SourceType = WishlistSourceType.DeezerPlaylist,
            DeezerPlaylistId = "pl1",
            Name = "RapCaviar",
            RemoteChecksum = "chk-1",
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();

        var deezer = new FakeDeezerCatalogService();
        deezer.Playlists["pl1"] = new DeezerPlaylistSummary("pl1", "RapCaviar", null, null, 2, null, "chk-1");
        deezer.PlaylistTracks["pl1"] =
        [
            new DeezerPlaylistTrack("d2", "Song Two", "Artist B", null, 200_000, null),
            new DeezerPlaylistTrack("d1", "Song One", "Artist A", null, 200_000, null),
        ];

        await CreateService(db, new FakeSpotifyApi(), deezer).SyncSourceAsync(Owner, source, default);

        var recorded = await db.WishlistSourceTracks.IgnoreQueryFilters()
            .Where(t => t.WishlistSourceId == source.Id)
            .OrderBy(t => t.Position)
            .Select(t => t.WishlistItem.DeezerTrackId)
            .ToListAsync();
        Assert.Equal(["d2", "d1"], recorded);
        Assert.NotNull(source.TracksRecordedAtUtc);
    }

    [Fact]
    public async Task SyncSource_YouTubePlaylist_RecordsTheListInOrder()
    {
        await using var db = CreateDbContext();
        var source = await AddYouTubeSourceAsync(db);
        var reader = new FakeYouTubePlaylistReader();
        reader.Playlists[YouTubeListId] = FakeYouTubePlaylistReader.Playlist(YouTubeListId, "Cool music",
            new YouTubePlaylistEntry("vid00000002", "Artist - Two", 200_000),
            new YouTubePlaylistEntry("vid00000001", "Artist - One", 200_000));

        await CreateService(db, new FakeSpotifyApi(), youTubePlaylists: reader).SyncSourceAsync(Owner, source, default);

        var recorded = await db.WishlistSourceTracks.IgnoreQueryFilters()
            .Where(t => t.WishlistSourceId == source.Id)
            .OrderBy(t => t.Position)
            .Select(t => t.WishlistItem.YouTubeVideoId)
            .ToListAsync();
        Assert.Equal(["vid00000002", "vid00000001"], recorded);
    }

    private static Task<List<string?>> RecordedSpotifyIdsAsync(MusicHoarderDbContext db, int sourceId) =>
        db.WishlistSourceTracks.IgnoreQueryFilters()
            .Where(t => t.WishlistSourceId == sourceId)
            .OrderBy(t => t.Position)
            .Select(t => t.WishlistItem.SpotifyTrackId)
            .ToListAsync();

    private static async Task<WishlistSource> AddYouTubeSourceAsync(MusicHoarderDbContext db, string name = "Cool music")
    {
        var source = new WishlistSource
        {
            OwnerUserId = Owner,
            SourceType = WishlistSourceType.YouTubePlaylist,
            YouTubePlaylistId = YouTubeListId,
            Name = name,
            AutoSync = true,
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();
        return source;
    }

    private const string ArchiveId = "37i9dQZF1DXcBWIGoYBM5M";

    [Fact]
    public async Task AddSource_ArchivedPlaylist_CreatesItemsWithSpotifyIdsAndNeedsNoSpotifyAccount()
    {
        await using var db = CreateDbContext();
        var archive = new FakeSpotifyPlaylistArchive()
            .With(FakeSpotifyPlaylistArchive.Playlist(ArchiveId, "Today's Top Hits", "snap-1"),
                FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa1", "Song One", "Ann", "Bob"),
                FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa2", "Song Two"));
        archive.Covers[ArchiveId] = "https://i.scdn.co/cover";
        var service = CreateService(db, new FakeSpotifyApi(), archive: archive);

        var result = await service.SyncSourceAsync(
            Owner, await service.CreateOrUpdateSourceAsync(Owner, WishlistSourceType.SpotifyArchivePlaylist, ArchiveId, autoSync: true, default), default);

        Assert.Equal(2, result.Added);
        var source = await db.WishlistSources.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(("Today's Top Hits", "https://i.scdn.co/cover", ArchiveId), (source.Name, source.ImageUrl, source.SpotifyPlaylistId));
        Assert.False(source.NeedsSpotify);
        Assert.Equal("snap-1", source.RemoteChecksum);
        var first = await db.WishlistItems.IgnoreQueryFilters().SingleAsync(i => i.SpotifyTrackId == "0aaaaaaaaaaaaaaaaaaaa1");
        Assert.Equal(("Song One", "Ann, Bob", "Album", 200_000), (first.Title, first.Artist, first.Album, first.DurationMs));
        Assert.Equal(new DateTime(2026, 11, 6, 5, 2, 41, DateTimeKind.Utc), first.SpotifyAddedAtUtc);
        Assert.Null(first.Isrc);
        Assert.Equal(WishlistItemStatus.Pending, first.Status);
    }

    [Fact]
    public async Task SyncSource_ArchivedPlaylist_DoesNotDuplicateATrackAlreadyOnTheWishlist_AndRecordsRemoteOrder()
    {
        await using var db = CreateDbContext();
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = Owner,
            SpotifyTrackId = "0aaaaaaaaaaaaaaaaaaaa2",
            Title = "Liked already",
            Artist = "Artist",
            Status = WishlistItemStatus.Downloaded,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        var source = ArchiveSource();
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();
        var archive = new FakeSpotifyPlaylistArchive()
            .With(FakeSpotifyPlaylistArchive.Playlist(ArchiveId),
                FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa1", "First"),
                FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa2", "Second"),
                FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa3", "Third"));
        var service = CreateService(db, new FakeSpotifyApi(), archive: archive);

        var result = await service.SyncSourceAsync(Owner, source, default);

        Assert.Equal((2, 1), (result.Added, result.AlreadyPresent));
        Assert.Equal(3, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
        var recorded = await db.WishlistSourceTracks.IgnoreQueryFilters()
            .Where(t => t.WishlistSourceId == source.Id).OrderBy(t => t.Position)
            .Select(t => t.WishlistItem!.SpotifyTrackId).ToListAsync();
        Assert.Equal(["0aaaaaaaaaaaaaaaaaaaa1", "0aaaaaaaaaaaaaaaaaaaa2", "0aaaaaaaaaaaaaaaaaaaa3"], recorded);
        Assert.NotNull(source.TracksRecordedAtUtc);
    }

    [Fact]
    public async Task SyncSource_ArchivedPlaylist_UnchangedSnapshot_SkipsTheRead_ButAChangedOneAddsNewTracks()
    {
        await using var db = CreateDbContext();
        var source = ArchiveSource();
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();
        var archive = new FakeSpotifyPlaylistArchive()
            .With(FakeSpotifyPlaylistArchive.Playlist(ArchiveId, snapshotId: "snap-1"),
                FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa1", "First"));
        var service = CreateService(db, new FakeSpotifyApi(), archive: archive);
        await service.SyncSourceAsync(Owner, source, default);

        archive.With(FakeSpotifyPlaylistArchive.Playlist(ArchiveId, snapshotId: "snap-1"),
            FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa1", "First"),
            FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa2", "Sneaked in"));
        var skipped = await service.SyncSourceAsync(Owner, source, default);
        Assert.Equal(0, skipped.Added);

        archive.With(FakeSpotifyPlaylistArchive.Playlist(ArchiveId, snapshotId: "snap-2"),
            FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa1", "First"),
            FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa2", "Second"));
        var changed = await service.SyncSourceAsync(Owner, source, default);
        Assert.Equal(1, changed.Added);
        Assert.Equal("snap-2", source.RemoteChecksum);
    }

    [Fact]
    public async Task SyncSource_ArchivedPlaylist_ArchiveUnavailable_ChangesNothing()
    {
        await using var db = CreateDbContext();
        var source = ArchiveSource();
        source.RemoteChecksum = "snap-1";
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();
        var service = CreateService(db, new FakeSpotifyApi(), archive: new FakeSpotifyPlaylistArchive());

        var result = await service.SyncSourceAsync(Owner, source, default);

        Assert.Equal(0, result.Added);
        Assert.Equal("snap-1", source.RemoteChecksum);
        Assert.Null(source.LastSyncedAtUtc);
        Assert.Empty(await db.WishlistItems.IgnoreQueryFilters().ToListAsync());
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("0aaaaaaaaaaaaaaaaaaaa")]
    [InlineData("")]
    public async Task AddSource_ArchivedPlaylist_RejectsAnIdThatIsNotASpotifyId(string id)
    {
        await using var db = CreateDbContext();
        var service = CreateService(db, new FakeSpotifyApi());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateOrUpdateSourceAsync(Owner, WishlistSourceType.SpotifyArchivePlaylist, id, false, default));
    }

    private static WishlistSource ArchiveSource() => new()
    {
        OwnerUserId = Owner,
        SourceType = WishlistSourceType.SpotifyArchivePlaylist,
        SpotifyPlaylistId = ArchiveId,
        Name = "Today's Top Hits",
        CreatedAtUtc = DateTime.UtcNow,
    };

    // ── Member request quota ─────────────────────────────────────────────

    private static readonly Guid Member = TestUsers.FriendId;

    [Fact]
    public async Task A_members_youtube_sync_queues_the_audio_without_asking_for_the_music_video()
    {
        await using var db = CreateDbContext();
        db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
        var source = await AddYouTubeSourceAsync(db);
        source.OwnerUserId = Member;
        await db.SaveChangesAsync();
        var reader = new FakeYouTubePlaylistReader();
        reader.Playlists[YouTubeListId] = FakeYouTubePlaylistReader.Playlist(YouTubeListId, "Cool music",
            new YouTubePlaylistEntry("ZJzr2Dsputk", "Kendrick Lamar - Alright (Official Music Video)", 415_000));
        var service = CreateService(db, new FakeSpotifyApi(), youTubePlaylists: reader, youTubeVideos: new FakeYouTubeMetadataResolver());

        await service.SyncSourceAsync(Member, source, default);

        Assert.False((await db.WishlistItems.IgnoreQueryFilters().SingleAsync()).DownloadMusicVideo);
    }

    [Theory]
    [InlineData("LL")]
    [InlineData("WL")]
    [InlineData("LM")]
    [InlineData("PL x/../y")]
    public async Task A_members_source_on_an_account_list_is_never_read_and_the_library_owners_still_is(string listId)
    {
        await using var db = CreateDbContext();
        db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
        var members = await AddYouTubeSourceAsync(db);
        members.OwnerUserId = Member;
        members.YouTubePlaylistId = listId;
        var libraryOwners = await AddYouTubeSourceAsync(db);
        libraryOwners.YouTubePlaylistId = listId;
        await db.SaveChangesAsync();
        var reader = new FakeYouTubePlaylistReader();
        reader.Playlists[listId] = FakeYouTubePlaylistReader.Playlist(listId, "Liked videos",
            new YouTubePlaylistEntry("aaaaaaaaaaa", "X - A", 200_000));
        var service = CreateService(db, new FakeSpotifyApi(), youTubePlaylists: reader, youTubeVideos: new FakeYouTubeMetadataResolver());

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SyncSourceAsync(Member, members, default));
        Assert.Empty(reader.Reads);

        await service.SyncSourceAsync(Owner, libraryOwners, default);
        Assert.Equal([(listId, (int?)null)], reader.Reads);
    }

    [Theory]
    [InlineData("LL")]
    [InlineData("wl")]
    [InlineData("LM")]
    public async Task A_member_cannot_subscribe_to_an_account_list_and_the_library_owner_can(string listId)
    {
        await using var db = CreateDbContext();
        var reader = new FakeYouTubePlaylistReader();
        reader.Playlists[listId] = FakeYouTubePlaylistReader.Playlist(listId, "Liked videos");
        var service = CreateService(db, new FakeSpotifyApi(), youTubePlaylists: reader);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateOrUpdateSourceAsync(Member, WishlistSourceType.YouTubePlaylist, listId, autoSync: true, default));
        Assert.Empty(reader.Reads);
        Assert.Empty(await db.WishlistSources.IgnoreQueryFilters().ToListAsync());

        var source = await service.CreateOrUpdateSourceAsync(Owner, WishlistSourceType.YouTubePlaylist, listId, autoSync: true, default);
        Assert.Equal("Liked videos", source.Name);
    }

    [Fact]
    public async Task A_members_Deezer_sync_adds_up_to_their_quota_and_the_rest_once_requests_have_downloaded()
    {
        await using var db = CreateDbContext();
        db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
        var source = new WishlistSource
        {
            OwnerUserId = Member,
            SourceType = WishlistSourceType.DeezerPlaylist,
            DeezerPlaylistId = "pl1",
            Name = "RapCaviar",
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();
        var deezer = new FakeDeezerCatalogService();
        deezer.Playlists["pl1"] = new DeezerPlaylistSummary("pl1", "RapCaviar", null, null, 3, null, "chk-1");
        deezer.PlaylistTracks["pl1"] =
        [
            new DeezerPlaylistTrack("d1", "One", "A", null, 200_000, null),
            new DeezerPlaylistTrack("d2", "Two", "A", null, 200_000, null),
            new DeezerPlaylistTrack("d3", "Three", "A", null, 200_000, null),
        ];
        var service = CreateService(db, new FakeSpotifyApi(), deezer, options: new MusicEnricherOptions { MemberMaxOutstandingRequests = 2 });

        var first = await service.SyncSourceAsync(Member, source, default);

        Assert.Equal((2, 1), (first.Added, first.LeftOut));
        Assert.Null(source.RemoteChecksum);

        await db.WishlistItems.IgnoreQueryFilters().ForEachAsync(w => w.Status = WishlistItemStatus.Downloaded);
        await db.SaveChangesAsync();
        var second = await service.SyncSourceAsync(Member, source, default);

        Assert.Equal((1, 0), (second.Added, second.LeftOut));
        Assert.Equal("chk-1", source.RemoteChecksum);
        Assert.Equal(["d1", "d2", "d3"],
            await db.WishlistItems.IgnoreQueryFilters().OrderBy(w => w.DeezerTrackId).Select(w => w.DeezerTrackId).ToListAsync());
    }

    [Fact]
    public async Task A_members_archive_sync_cut_short_keeps_reading_the_snapshot_until_every_track_is_added()
    {
        await using var db = CreateDbContext();
        db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
        var source = ArchiveSource();
        source.OwnerUserId = Member;
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();
        var archive = new FakeSpotifyPlaylistArchive().With(FakeSpotifyPlaylistArchive.Playlist(ArchiveId),
            FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa1", "One"),
            FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa2", "Two"));
        var service = CreateService(db, new FakeSpotifyApi(), archive: archive,
            options: new MusicEnricherOptions { MemberMaxOutstandingRequests = 1 });

        var first = await service.SyncSourceAsync(Member, source, default);
        Assert.Equal((1, 1), (first.Added, first.LeftOut));
        Assert.Null(source.RemoteChecksum);

        (await db.WishlistItems.IgnoreQueryFilters().SingleAsync()).Status = WishlistItemStatus.Downloaded;
        await db.SaveChangesAsync();
        var second = await service.SyncSourceAsync(Member, source, default);

        Assert.Equal((1, 0), (second.Added, second.LeftOut));
        Assert.Equal("snap-1", source.RemoteChecksum);
    }

    [Fact]
    public async Task A_members_YouTube_sync_probes_only_the_videos_their_quota_has_room_for()
    {
        await using var db = CreateDbContext();
        db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
        var source = await AddYouTubeSourceAsync(db);
        source.OwnerUserId = Member;
        await db.SaveChangesAsync();
        var reader = new FakeYouTubePlaylistReader();
        reader.Playlists[YouTubeListId] = FakeYouTubePlaylistReader.Playlist(YouTubeListId, "Cool music",
            new YouTubePlaylistEntry("aaaaaaaaaaa", "X - A", 200_000),
            new YouTubePlaylistEntry("bbbbbbbbbbb", "X - B", 200_000),
            new YouTubePlaylistEntry("ccccccccccc", "X - C", 200_000));
        var videos = new FakeYouTubeMetadataResolver();
        foreach (var id in new[] { "aaaaaaaaaaa", "bbbbbbbbbbb", "ccccccccccc" })
            videos.Videos[$"https://www.youtube.com/watch?v={id}"] = new YouTubeProbeResult(id, "X", null, 200_000, null);
        var service = CreateService(db, new FakeSpotifyApi(), youTubePlaylists: reader, youTubeVideos: videos,
            options: new MusicEnricherOptions { MemberMaxOutstandingRequests = 1 });

        var result = await service.SyncSourceAsync(Member, source, default);

        Assert.Equal((1, 2), (result.Added, result.LeftOut));
        Assert.Equal(["https://www.youtube.com/watch?v=aaaaaaaaaaa"], videos.Probes);
    }

    [Fact]
    public async Task An_admins_sync_is_never_limited()
    {
        await using var db = CreateDbContext();
        var promoted = TestUsers.SecondFriendId;
        db.Users.Add(DownloadOwnersTests.Account(promoted, UserRole.Admin, Capability.None));
        var library = ArchiveSource();
        var theirs = ArchiveSource();
        theirs.OwnerUserId = promoted;
        db.WishlistSources.AddRange(library, theirs);
        await db.SaveChangesAsync();
        var archive = new FakeSpotifyPlaylistArchive().With(FakeSpotifyPlaylistArchive.Playlist(ArchiveId),
            FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa1", "One"),
            FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa2", "Two"));
        var service = CreateService(db, new FakeSpotifyApi(), archive: archive,
            options: new MusicEnricherOptions { MemberMaxOutstandingRequests = 1 });

        var mine = await service.SyncSourceAsync(Owner, library, default);
        var other = await service.SyncSourceAsync(promoted, theirs, default);

        Assert.Equal((2, 0), (mine.Added, mine.LeftOut));
        Assert.Equal((2, 0), (other.Added, other.LeftOut));
    }

    [Fact]
    public async Task Two_of_a_members_syncs_running_at_once_add_no_more_than_their_quota_between_them()
    {
        var name = Guid.NewGuid().ToString("N");
        var member = Guid.NewGuid();
        await using (var seed = CreateDbContext(name))
        {
            seed.Users.Add(DownloadOwnersTests.Account(member, UserRole.Member, Capability.DownloadMusic));
            seed.WishlistSources.AddRange(YouTubeSource(member, "PLone"), YouTubeSource(member, "PLtwo"));
            await seed.SaveChangesAsync();
        }
        var reader = new FakeYouTubePlaylistReader();
        reader.Playlists["PLone"] = FakeYouTubePlaylistReader.Playlist("PLone", "One",
            new YouTubePlaylistEntry("aaaaaaaaaa1", "X - A1", 200_000), new YouTubePlaylistEntry("aaaaaaaaaa2", "X - A2", 200_000));
        reader.Playlists["PLtwo"] = FakeYouTubePlaylistReader.Playlist("PLtwo", "Two",
            new YouTubePlaylistEntry("bbbbbbbbbb1", "X - B1", 200_000), new YouTubePlaylistEntry("bbbbbbbbbb2", "X - B2", 200_000));
        // Both syncs are past reading the room before either saves anything.
        var arrived = 0;
        var bothProbing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<WishlistSyncResult> Sync(string playlistId)
        {
            await using var db = CreateDbContext(name);
            var source = await db.WishlistSources.IgnoreQueryFilters().SingleAsync(s => s.YouTubePlaylistId == playlistId);
            var videos = new FakeYouTubeMetadataResolver
            {
                OnProbe = async _ =>
                {
                    if (Interlocked.Increment(ref arrived) == 2) bothProbing.SetResult();
                    await bothProbing.Task.WaitAsync(TimeSpan.FromSeconds(10));
                },
            };
            var service = CreateService(db, new FakeSpotifyApi(), youTubePlaylists: reader, youTubeVideos: videos,
                options: new MusicEnricherOptions { MemberMaxOutstandingRequests = 2 });
            return await service.SyncSourceAsync(member, source, default);
        }

        var results = await Task.WhenAll(Task.Run(() => Sync("PLone")), Task.Run(() => Sync("PLtwo")));

        await using var check = CreateDbContext(name);
        Assert.Equal(2, await check.WishlistItems.IgnoreQueryFilters().CountAsync());
        Assert.Equal((2, 2), (results.Sum(r => r.Added), results.Sum(r => r.LeftOut)));
    }

    [Fact]
    public async Task A_members_Deezer_sync_cut_short_reads_the_playlist_again_even_once_it_is_back_to_an_earlier_checksum()
    {
        await using var db = CreateDbContext();
        db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
        var source = new WishlistSource
        {
            OwnerUserId = Member,
            SourceType = WishlistSourceType.DeezerPlaylist,
            DeezerPlaylistId = "pl1",
            Name = "RapCaviar",
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();
        var deezer = new FakeDeezerCatalogService();
        var service = CreateService(db, new FakeSpotifyApi(), deezer, options: new MusicEnricherOptions { MemberMaxOutstandingRequests = 1 });

        Remote("chk-1", "d1");
        await service.SyncSourceAsync(Member, source, default);
        await DownloadAllAsync(db);
        Remote("chk-2", "d1", "d2", "d3");
        Assert.Equal(1, (await service.SyncSourceAsync(Member, source, default)).LeftOut);
        Remote("chk-1", "d1");
        await service.SyncSourceAsync(Member, source, default);

        Assert.Equal(["d1"], await RecordedAsync(db, source, w => w.DeezerTrackId));

        void Remote(string checksum, params string[] ids)
        {
            deezer.Playlists["pl1"] = new DeezerPlaylistSummary("pl1", "RapCaviar", null, null, ids.Length, null, checksum);
            deezer.PlaylistTracks["pl1"] = [.. ids.Select(id => new DeezerPlaylistTrack(id, id, "A", null, 200_000, null))];
        }
    }

    [Fact]
    public async Task A_members_archive_sync_cut_short_reads_the_snapshot_again_even_once_it_is_back_to_an_earlier_one()
    {
        await using var db = CreateDbContext();
        db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
        var source = ArchiveSource();
        source.OwnerUserId = Member;
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();
        var archive = new FakeSpotifyPlaylistArchive();
        var service = CreateService(db, new FakeSpotifyApi(), archive: archive,
            options: new MusicEnricherOptions { MemberMaxOutstandingRequests = 1 });
        var one = FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa1", "One");

        archive.With(FakeSpotifyPlaylistArchive.Playlist(ArchiveId, snapshotId: "snap-1"), one);
        await service.SyncSourceAsync(Member, source, default);
        await DownloadAllAsync(db);
        archive.With(FakeSpotifyPlaylistArchive.Playlist(ArchiveId, snapshotId: "snap-2"), one,
            FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa2", "Two"),
            FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa3", "Three"));
        Assert.Equal(1, (await service.SyncSourceAsync(Member, source, default)).LeftOut);
        archive.With(FakeSpotifyPlaylistArchive.Playlist(ArchiveId, snapshotId: "snap-1"), one);
        await service.SyncSourceAsync(Member, source, default);

        Assert.Equal(["0aaaaaaaaaaaaaaaaaaaa1"], await RecordedAsync(db, source, w => w.SpotifyTrackId));
    }

    [Fact]
    public async Task A_members_Deezer_sync_with_no_room_keeps_a_track_linked_through_its_Spotify_id_on_the_playlist()
    {
        await using var db = CreateDbContext();
        db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
        var liked = new WishlistItem
        {
            OwnerUserId = Member, SpotifyTrackId = "sp1", Title = "One", Artist = "A",
            Status = WishlistItemStatus.Downloaded, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
        };
        var source = DeezerSource(Member);
        db.AddRange(liked, source);
        await db.SaveChangesAsync();
        var deezer = new FakeDeezerCatalogService();
        deezer.TracksById["d1"] = DeezerDetail("d1", "ISRC1");
        deezer.TracksById["d2"] = DeezerDetail("d2", "ISRC2");
        var resolver = new FakeSpotifyIsrcResolver();
        resolver.ByIsrc["ISRC1"] = "sp1";
        var service = CreateService(db, new FakeSpotifyApi(), deezer, resolver,
            options: new MusicEnricherOptions { MemberMaxOutstandingRequests = 1 });

        Remote(deezer, "chk-1", "d1");
        await service.SyncSourceAsync(Member, source, default);
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = Member, DeezerTrackId = "elsewhere", Title = "Waiting", Artist = "B",
            Status = WishlistItemStatus.Pending, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        Remote(deezer, "chk-2", "d1", "d2");
        var full = await service.SyncSourceAsync(Member, source, default);

        Assert.Equal(1, full.LeftOut);
        Assert.Equal(["sp1"], await RecordedAsync(db, source, w => w.SpotifyTrackId));
    }

    [PostgresFact]
    public async Task A_members_Deezer_sync_skips_a_track_another_request_saved_meanwhile_and_records_what_it_left_out()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var member = Guid.NewGuid();
        await using var db = database.NewContext();
        db.Users.Add(DownloadOwnersTests.Account(member, UserRole.Member, Capability.DownloadMusic));
        var source = DeezerSource(member);
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();
        var deezer = new FakeDeezerCatalogService();
        Remote(deezer, "chk-1", "d1", "d2", "d3");
        var options = new MusicEnricherOptions { MemberMaxOutstandingRequests = 2 };
        var service = CreateService(db, new FakeSpotifyApi(), deezer, options: options);

        var result = await SyncWhileAnotherRequestSavesAsync(database, member, options,
            () => service.SyncSourceAsync(member, source, default),
            new WishlistItem { DeezerTrackId = "d1", Title = "d1", Artist = "A" });

        Assert.Equal((1, 1, 1), (result.Added, result.AlreadyPresent, result.LeftOut));
        await using var check = database.NewContext();
        Assert.True((await check.WishlistSources.IgnoreQueryFilters().SingleAsync()).CutShortByQuota);
    }

    [PostgresFact]
    public async Task A_members_archive_sync_skips_a_track_another_request_saved_meanwhile_and_records_what_it_left_out()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var member = Guid.NewGuid();
        await using var db = database.NewContext();
        db.Users.Add(DownloadOwnersTests.Account(member, UserRole.Member, Capability.DownloadMusic));
        var source = ArchiveSource();
        source.OwnerUserId = member;
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();
        var archive = new FakeSpotifyPlaylistArchive().With(FakeSpotifyPlaylistArchive.Playlist(ArchiveId),
            FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa1", "One"),
            FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa2", "Two"),
            FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa3", "Three"));
        var options = new MusicEnricherOptions { MemberMaxOutstandingRequests = 2 };
        var service = CreateService(db, new FakeSpotifyApi(), archive: archive, options: options);

        var result = await SyncWhileAnotherRequestSavesAsync(database, member, options,
            () => service.SyncSourceAsync(member, source, default),
            new WishlistItem { SpotifyTrackId = "0aaaaaaaaaaaaaaaaaaaa1", Title = "One", Artist = "Artist" });

        Assert.Equal((1, 1, 1), (result.Added, result.AlreadyPresent, result.LeftOut));
        await using var check = database.NewContext();
        Assert.True((await check.WishlistSources.IgnoreQueryFilters().SingleAsync()).CutShortByQuota);
    }

    /// <summary>
    /// Runs <paramref name="sync"/> while another of the member's requests holds their admission, and
    /// has that request save <paramref name="saved"/> once the sync has read what is on the wishlist.
    /// </summary>
    private static async Task<WishlistSyncResult> SyncWhileAnotherRequestSavesAsync(
        PostgresTestDatabase database, Guid member, MusicEnricherOptions options,
        Func<Task<WishlistSyncResult>> sync, WishlistItem saved)
    {
        await using var other = database.NewContext();
        Task<WishlistSyncResult> syncing;
        using (await MemberQuotas.AdmitRequestsAsync(other, options, new QuotaHolder(member, Exempt: false), default))
        {
            syncing = Task.Run(sync);
            await Task.WhenAny(syncing, Task.Delay(TimeSpan.FromMilliseconds(500)));
            saved.OwnerUserId = member;
            saved.Status = WishlistItemStatus.Pending;
            saved.CreatedAtUtc = saved.UpdatedAtUtc = DateTime.UtcNow;
            other.WishlistItems.Add(saved);
            await other.SaveChangesAsync();
        }
        return await syncing;
    }

    // ── Chunked bounded-parallel sync benchmarks & regressions ─────────────

    [Fact]
    public async Task SyncSource_DeezerPlaylist_200Tracks_RunsChunkedParallelWithSingleSettingsQueryAndBatchCommits()
    {
        const int trackCount = 200;
        var saveCounter = new SaveChangesCountingInterceptor();
        var dbName = Guid.NewGuid().ToString("N");
        var dbOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName)
            .AddInterceptors(saveCounter)
            .Options;

        await using var db = new MusicHoarderDbContext(dbOptions);
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = Owner,
            ClientId = "test-client-id",
            ClientSecret = "test-client-secret",
        });
        var source = DeezerSource(Owner);
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();
        saveCounter.Reset();

        var tracks = Enumerable.Range(0, trackCount)
            .Select(i => new DeezerPlaylistTrack($"d{i:D3}", $"Song {i}", "Artist", "Album", 200_000, null))
            .ToList();
        var barrier = new ConcurrencyBarrier(WishlistService.DeezerMaxConcurrency);
        var deezer = new DelayedDeezerCatalogService(delayMs: 0, barrier)
        {
            Playlist = new DeezerPlaylistSummary("pl1", "Big Deezer", null, null, trackCount, null, "chk-200"),
            Tracks = tracks,
        };

        var scopeFactory = new CountingScopeFactory(dbName);
        var catalog = new FakeSpotifyCatalogSearch();
        var isrcResolver = new SpotifyIsrcResolver(
            catalog,
            scopeFactory,
            new TestOwnerLookupService(),
            Microsoft.Extensions.Options.Options.Create(new SpotifyOptions()),
            NullLogger<SpotifyIsrcResolver>.Instance);

        var batches = new List<int>();
        var service = CreateService(db, new FakeSpotifyApi(), deezer, isrcResolver);

        var result = await service.SyncSourceAsync(
            Owner,
            source,
            default,
            onBatchPersisted: (count, _) =>
            {
                batches.Add(count);
                return Task.CompletedTask;
            });

        Assert.Equal(trackCount, result.Added);
        Assert.False(barrier.WaitedAlone, $"Expected {WishlistService.DeezerMaxConcurrency} lookups to run at the same time, but they ran one after another.");
        Assert.Equal(WishlistService.DeezerMaxConcurrency, deezer.MaxInFlight);
        // SpotifySettings queried exactly once via one DI scope for all 200 tracks.
        Assert.Equal(1, scopeFactory.ScopeCount);
        // 200 / 25 = 8 chunk commits + 2 finalization saves (RecordSourceTracksAsync + LastSyncedAtUtc).
        Assert.Equal(8, batches.Count);
        Assert.True(saveCounter.Count <= 10, $"Expected <= 10 SaveChangesAsync calls (batched per chunk), got {saveCounter.Count}.");
        Assert.Equal(trackCount, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
        Assert.Equal(tracks.Select(t => (string?)t.Id).ToList(), await RecordedAsync(db, source, w => w.DeezerTrackId));
    }

    [Fact]
    public async Task SyncSource_YouTubePlaylist_60Videos_RunsChunkedParallelWithBatchedPreProbeAndBatchCommits()
    {
        const int videoCount = 60;
        var saveCounter = new SaveChangesCountingInterceptor();
        var wishlistItemQueries = 0;
        var dbOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .AddInterceptors(saveCounter)
            .LogTo(
                msg =>
                {
                    if (msg.Contains("WishlistItems", StringComparison.Ordinal))
                        Interlocked.Increment(ref wishlistItemQueries);
                },
                [Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.QueryExecutionPlanned])
            .Options;

        await using var db = new MusicHoarderDbContext(dbOptions);
        var source = await AddYouTubeSourceAsync(db);
        saveCounter.Reset();
        Volatile.Write(ref wishlistItemQueries, 0);

        var entries = Enumerable.Range(0, videoCount)
            .Select(i => new YouTubePlaylistEntry($"vid{i:D8}", $"Artist - Video {i}", 200_000))
            .ToList();
        var reader = new FakeYouTubePlaylistReader();
        reader.Playlists[YouTubeListId] = FakeYouTubePlaylistReader.Playlist(YouTubeListId, "Big YouTube", [.. entries]);

        var inFlight = 0;
        var maxInFlight = 0;
        var barrier = new ConcurrencyBarrier(WishlistService.YouTubeMaxConcurrency);
        var videos = new FakeYouTubeMetadataResolver
        {
            OnProbe = async _ =>
            {
                var current = Interlocked.Increment(ref inFlight);
                UpdateMax(ref maxInFlight, current);
                try
                {
                    await barrier.ArriveAsync();
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            },
        };
        foreach (var entry in entries)
            videos.Videos[$"https://www.youtube.com/watch?v={entry.VideoId}"] = new YouTubeProbeResult(entry.Title, "Artist", null, 200_000, null);

        var batches = new List<int>();
        var service = CreateService(db, new FakeSpotifyApi(), youTubePlaylists: reader, youTubeVideos: videos);

        var result = await service.SyncSourceAsync(
            Owner,
            source,
            default,
            onBatchPersisted: (count, _) =>
            {
                batches.Add(count);
                return Task.CompletedTask;
            });

        Assert.Equal(videoCount, result.Added);
        Assert.False(barrier.WaitedAlone, $"Expected {WishlistService.YouTubeMaxConcurrency} probes to run at the same time, but they ran one after another.");
        Assert.Equal(WishlistService.YouTubeMaxConcurrency, maxInFlight);
        // 60 / 10 = 6 chunk commits + 2 finalization saves.
        Assert.Equal(6, batches.Count);
        Assert.True(saveCounter.Count <= 8, $"Expected <= 8 SaveChangesAsync calls (batched per chunk), got {saveCounter.Count}.");
        // 1 initial seen query + 6 per-chunk pre-probe Contains queries + 1 final RecordYouTubeSourceTracksAsync query.
        var totalQueries = Volatile.Read(ref wishlistItemQueries);
        Assert.True(totalQueries <= 10, $"Expected <= 10 WishlistItems queries (per-chunk pre-probe), got {totalQueries}.");
        Assert.Equal(videoCount, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
        Assert.Equal(entries.Select(e => (string?)e.VideoId).ToList(), await RecordedAsync(db, source, w => w.YouTubeVideoId));
    }

    [Fact]
    public async Task Concurrent_Deezer_and_YouTube_chunk_commits_respect_member_quota_and_stay_parallel_and_batched()
    {
        const int quota = 12;
        const int itemsPerSource = 15;
        var dbName = Guid.NewGuid().ToString("N");
        var member = Guid.NewGuid();

        await using (var seed = CreateDbContext(dbName))
        {
            seed.Users.Add(DownloadOwnersTests.Account(member, UserRole.Member, Capability.DownloadMusic));
            seed.WishlistSources.AddRange(DeezerSource(member), YouTubeSource(member, "PLquota"));
            await seed.SaveChangesAsync();
        }

        var deezer = new DelayedDeezerCatalogService(delayMs: 25)
        {
            Playlist = new DeezerPlaylistSummary("pl1", "Member Deezer", null, null, itemsPerSource, null, "chk-q"),
            Tracks = Enumerable.Range(0, itemsPerSource)
                .Select(i => new DeezerPlaylistTrack($"dq{i:D2}", $"Song {i}", "A", null, 200_000, null))
                .ToList(),
        };

        var reader = new FakeYouTubePlaylistReader();
        reader.Playlists["PLquota"] = FakeYouTubePlaylistReader.Playlist("PLquota", "Member YouTube",
            [.. Enumerable.Range(0, itemsPerSource).Select(i => new YouTubePlaylistEntry($"ytq000000{i:D2}", $"A - Song {i}", 200_000))]);

        var ytInFlight = 0;
        var ytMaxInFlight = 0;
        var videos = new FakeYouTubeMetadataResolver
        {
            OnProbe = async _ =>
            {
                var current = Interlocked.Increment(ref ytInFlight);
                UpdateMax(ref ytMaxInFlight, current);
                try { await Task.Delay(25); }
                finally { Interlocked.Decrement(ref ytInFlight); }
            },
        };

        var deezerSaves = new SaveChangesCountingInterceptor();
        var ytSaves = new SaveChangesCountingInterceptor();
        var options = new MusicEnricherOptions { MemberMaxOutstandingRequests = quota };

        async Task<WishlistSyncResult> RunDeezerAsync()
        {
            var opts = new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(dbName)
                .AddInterceptors(deezerSaves)
                .Options;
            await using var db = new MusicHoarderDbContext(opts);
            var source = await db.WishlistSources.IgnoreQueryFilters().SingleAsync(s => s.DeezerPlaylistId == "pl1");
            var svc = CreateService(db, new FakeSpotifyApi(), deezer, options: options);
            return await svc.SyncSourceAsync(member, source, default);
        }

        async Task<WishlistSyncResult> RunYouTubeAsync()
        {
            var opts = new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(dbName)
                .AddInterceptors(ytSaves)
                .Options;
            await using var db = new MusicHoarderDbContext(opts);
            var source = await db.WishlistSources.IgnoreQueryFilters().SingleAsync(s => s.YouTubePlaylistId == "PLquota");
            var svc = CreateService(db, new FakeSpotifyApi(), youTubePlaylists: reader, youTubeVideos: videos, options: options);
            return await svc.SyncSourceAsync(member, source, default);
        }

        var results = await Task.WhenAll(Task.Run(RunDeezerAsync), Task.Run(RunYouTubeAsync));

        await using var check = CreateDbContext(dbName);
        Assert.Equal(quota, await check.WishlistItems.IgnoreQueryFilters().CountAsync());
        Assert.Equal(quota, results.Sum(r => r.Added));
        Assert.Equal((itemsPerSource * 2) - quota, results.Sum(r => r.LeftOut));
        Assert.True(deezer.MaxInFlight > 1, "Deezer chunk lookups must run concurrently.");
        Assert.True(ytMaxInFlight > 1, "YouTube chunk probes must run concurrently.");
        // Chunked commits must stay well below per-item saves.
        Assert.True(deezerSaves.Count <= 6, $"Expected batched Deezer commits, got {deezerSaves.Count} SaveChangesAsync calls.");
        Assert.True(ytSaves.Count <= 6, $"Expected batched YouTube commits, got {ytSaves.Count} SaveChangesAsync calls.");
    }

    [Fact]
    public async Task SyncSource_DeezerAndYouTube_ChunkCommit_RecoversFrom23505UniqueViolationAndRefundsQuotaSlot()
    {
        // Deezer 23505 fallback: quota = 3, playlist = [d1, d2, d3, d4].
        // Chunk 1 tries to save [d1, d2, d3], collides on d2 (23505), detaches the batch, falls back to
        // per-item save (persisting d1 and d3, skipping d2 and refunding its quota slot), then chunk 2
        // consumes the refunded slot to persist d4.
        {
            var member = Guid.NewGuid();
            var interceptor = new UniqueViolationSimulatingInterceptor(item => item.DeezerTrackId == "d2");
            var opts = new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
                .AddInterceptors(interceptor)
                .Options;
            await using var db = new MusicHoarderDbContext(opts);
            db.Users.Add(DownloadOwnersTests.Account(member, UserRole.Member, Capability.DownloadMusic));
            var source = DeezerSource(member);
            db.WishlistSources.Add(source);
            await db.SaveChangesAsync();

            var deezer = new FakeDeezerCatalogService();
            Remote(deezer, "chk-23505", "d1", "d2", "d3", "d4");
            var svc = CreateService(db, new FakeSpotifyApi(), deezer,
                options: new MusicEnricherOptions { MemberMaxOutstandingRequests = 3 });

            var result = await svc.SyncSourceAsync(member, source, default);

            Assert.Equal((3, 1, 0), (result.Added, result.AlreadyPresent, result.LeftOut));
            Assert.Equal(["d1", "d3", "d4"],
                await db.WishlistItems.IgnoreQueryFilters().OrderBy(w => w.DeezerTrackId).Select(w => w.DeezerTrackId).ToListAsync());
        }

        // YouTube 23505 fallback: quota = 3, playlist = [v1, v2, v3, v4], collides on v2.
        {
            var member = Guid.NewGuid();
            var interceptor = new UniqueViolationSimulatingInterceptor(item => item.YouTubeVideoId == "vid00000002");
            var opts = new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
                .AddInterceptors(interceptor)
                .Options;
            await using var db = new MusicHoarderDbContext(opts);
            db.Users.Add(DownloadOwnersTests.Account(member, UserRole.Member, Capability.DownloadMusic));
            var source = YouTubeSource(member, "PL23505");
            db.WishlistSources.Add(source);
            await db.SaveChangesAsync();

            var reader = new FakeYouTubePlaylistReader();
            reader.Playlists["PL23505"] = FakeYouTubePlaylistReader.Playlist("PL23505", "Collide",
                new YouTubePlaylistEntry("vid00000001", "A - 1", 200_000),
                new YouTubePlaylistEntry("vid00000002", "A - 2", 200_000),
                new YouTubePlaylistEntry("vid00000003", "A - 3", 200_000),
                new YouTubePlaylistEntry("vid00000004", "A - 4", 200_000));
            var svc = CreateService(db, new FakeSpotifyApi(), youTubePlaylists: reader,
                options: new MusicEnricherOptions { MemberMaxOutstandingRequests = 3 });

            var result = await svc.SyncSourceAsync(member, source, default);

            Assert.Equal((3, 1, 0), (result.Added, result.AlreadyPresent, result.LeftOut));
            Assert.Equal(["vid00000001", "vid00000003", "vid00000004"],
                await db.WishlistItems.IgnoreQueryFilters().OrderBy(w => w.YouTubeVideoId).Select(w => w.YouTubeVideoId).ToListAsync());
        }
    }

    private static void UpdateMax(ref int target, int candidate)
    {
        while (true)
        {
            var current = Volatile.Read(ref target);
            if (candidate <= current) return;
            if (Interlocked.CompareExchange(ref target, candidate, current) == current) return;
        }
    }

    private sealed class SaveChangesCountingInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public void Reset() => Interlocked.Exchange(ref _count, 0);

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class UniqueViolationSimulatingInterceptor(Func<WishlistItem, bool> collides)
        : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is not null
                && eventData.Context.ChangeTracker.Entries<WishlistItem>()
                    .Any(e => e.State == EntityState.Added && collides(e.Entity)))
            {
                var pg = new Npgsql.PostgresException("duplicate key", "ERROR", "ERROR", Npgsql.PostgresErrorCodes.UniqueViolation);
                throw new DbUpdateException("Simulated 23505 unique violation", pg);
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class CountingScopeFactory(string dbName) : Microsoft.Extensions.DependencyInjection.IServiceScopeFactory
    {
        private int _scopeCount;
        public int ScopeCount => Volatile.Read(ref _scopeCount);

        public Microsoft.Extensions.DependencyInjection.IServiceScope CreateScope()
        {
            Interlocked.Increment(ref _scopeCount);
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            var opts = new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(dbName).Options;
            services.AddScoped(_ => new MusicHoarderDbContext(opts));
            var provider = services.BuildServiceProvider();
            return new OwnedScope(provider, provider.CreateScope());
        }

        private sealed class OwnedScope(
            Microsoft.Extensions.DependencyInjection.ServiceProvider root,
            Microsoft.Extensions.DependencyInjection.IServiceScope inner) : Microsoft.Extensions.DependencyInjection.IServiceScope
        {
            public IServiceProvider ServiceProvider => inner.ServiceProvider;
            public void Dispose()
            {
                inner.Dispose();
                root.Dispose();
            }
        }
    }

    private sealed class FakeSpotifyCatalogSearch : ISpotifyCatalogSearchService
    {
        public Task<IReadOnlyList<SpotifyCatalogTrack>> SearchTracksAsync(string clientId, string clientSecret, string query, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SpotifyCatalogTrack>>([]);

        public Task<SpotifyCatalogTrack?> GetTrackAsync(string clientId, string clientSecret, string trackId, CancellationToken ct = default) =>
            Task.FromResult<SpotifyCatalogTrack?>(null);

        public Task<string?> GetTrackAlbumIdAsync(string clientId, string clientSecret, string trackId, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);

        public Task<string?> SearchAlbumIdAsync(string clientId, string clientSecret, string artist, string album, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);

        public Task<IReadOnlyList<SpotifyAlbumCandidate>> SearchAlbumCandidatesAsync(string clientId, string clientSecret, string artist, string album, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SpotifyAlbumCandidate>>([]);

        public Task<IReadOnlyList<SpotifyArtistCandidate>> SearchArtistCandidatesAsync(string clientId, string clientSecret, string name, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SpotifyArtistCandidate>>([]);

        public Task<SpotifyAlbumDetail?> GetAlbumAsync(string clientId, string clientSecret, string albumId, CancellationToken ct = default) =>
            Task.FromResult<SpotifyAlbumDetail?>(null);

        public Task<string?> SearchTrackIdByIsrcAsync(string clientId, string clientSecret, string isrc, CancellationToken ct = default) =>
            Task.FromResult<string?>($"sp-{isrc}");

        public Task<SpotifyIsrcLookup> LookupTrackIdByIsrcAsync(string clientId, string clientSecret, string isrc, CancellationToken ct = default) =>
            Task.FromResult(SpotifyIsrcLookup.Found($"sp-{isrc}"));
    }

    /// <summary>
    /// Holds the first <c>size</c> callers until all of them are running at once, then lets everyone through.
    /// Only concurrent callers get there; run one after another, the first waits out the timeout alone and
    /// <see cref="WaitedAlone"/> reports it. This proves parallelism without a wall-clock bound, which a busy
    /// CI runner failed (a 1.62x "speedup" against a 2x floor).
    /// </summary>
    private sealed class ConcurrencyBarrier(int size)
    {
        private readonly TaskCompletionSource _full = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;
        private int _waitedAlone;
        public bool WaitedAlone => Volatile.Read(ref _waitedAlone) == 1;

        public async Task ArriveAsync(CancellationToken ct = default)
        {
            var arrived = Interlocked.Increment(ref _arrived);
            if (arrived == size) _full.TrySetResult();
            if (arrived > size) return;
            try
            {
                await _full.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            catch (TimeoutException)
            {
                Interlocked.Exchange(ref _waitedAlone, 1);
            }
        }
    }

    private sealed class DelayedDeezerCatalogService(int delayMs, ConcurrencyBarrier? barrier = null) : IDeezerCatalogService
    {
        private int _inFlight;
        private int _maxInFlight;
        public int MaxInFlight => Volatile.Read(ref _maxInFlight);
        public DeezerPlaylistSummary? Playlist { get; set; }
        public List<DeezerPlaylistTrack> Tracks { get; set; } = [];

        public Task<DeezerCatalogTrack?> LookupByIsrcAsync(string isrc, CancellationToken ct = default) =>
            Task.FromResult<DeezerCatalogTrack?>(null);

        public Task<IReadOnlyList<DeezerCatalogTrack>> SearchTracksAsync(string query, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DeezerCatalogTrack>>([]);

        public Task<IReadOnlyList<DeezerCatalogTrack>> SearchTracksAsync(string query, int limit, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DeezerCatalogTrack>>([]);

        public Task<string?> GetPreviewUrlAsync(string id, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);

        public async Task<DeezerCatalogTrack?> LookupByIdAsync(string id, CancellationToken ct = default)
        {
            var current = Interlocked.Increment(ref _inFlight);
            UpdateMax(ref _maxInFlight, current);
            try
            {
                if (barrier is not null) await barrier.ArriveAsync(ct);
                await Task.Delay(delayMs, ct);
                return new DeezerCatalogTrack(id, "Title", "Artist", "Album", 2024, 1, 200_000, $"ISRC-{id}");
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public Task<string?> SearchAlbumIdAsync(string artist, string album, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<DeezerAlbumCandidate>> SearchAlbumCandidatesAsync(string artist, string album, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DeezerAlbumCandidate>>([]);
        public Task<IReadOnlyList<DeezerAlbumCandidate>> SearchAlbumsAsync(string query, int limit, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DeezerAlbumCandidate>>([]);
        public Task<IReadOnlyList<DeezerArtistCandidate>> SearchArtistCandidatesAsync(string name, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DeezerArtistCandidate>>([]);
        public Task<IReadOnlyList<DeezerArtistCandidate>> SearchArtistsAsync(string query, int limit, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DeezerArtistCandidate>>([]);
        public Task<IReadOnlyList<DeezerCatalogTrack>?> GetArtistTopTracksAsync(string artistId, int limit, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DeezerCatalogTrack>?>([]);
        public Task<DeezerArtistCandidate?> GetArtistAsync(string artistId, CancellationToken ct = default) => Task.FromResult<DeezerArtistCandidate?>(null);
        public Task<IReadOnlyList<DeezerArtistRelease>?> GetArtistReleasesAsync(string artistId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DeezerArtistRelease>?>([]);
        public Task<DeezerAlbumDetail?> GetAlbumAsync(string albumId, CancellationToken ct = default) => Task.FromResult<DeezerAlbumDetail?>(null);
        public Task<DeezerPlaylistSummary?> GetPlaylistAsync(string id, CancellationToken ct = default) => Task.FromResult(Playlist);
        public Task<DeezerPlaylistTracksResult> GetPlaylistTracksAsync(string id, int? maxTracks = null, CancellationToken ct = default) =>
            Task.FromResult(new DeezerPlaylistTracksResult(Tracks, IsComplete: true));
    }

    private static WishlistSource DeezerSource(Guid owner) => new()
    {
        OwnerUserId = owner,
        SourceType = WishlistSourceType.DeezerPlaylist,
        DeezerPlaylistId = "pl1",
        Name = "RapCaviar",
        CreatedAtUtc = DateTime.UtcNow,
    };

    private static void Remote(FakeDeezerCatalogService deezer, string checksum, params string[] ids)
    {
        deezer.Playlists["pl1"] = new DeezerPlaylistSummary("pl1", "RapCaviar", null, null, ids.Length, null, checksum);
        deezer.PlaylistTracks["pl1"] = [.. ids.Select(id => new DeezerPlaylistTrack(id, id, "A", null, 200_000, null))];
    }

    private static async Task DownloadAllAsync(MusicHoarderDbContext db)
    {
        await db.WishlistItems.IgnoreQueryFilters().ForEachAsync(w => w.Status = WishlistItemStatus.Downloaded);
        await db.SaveChangesAsync();
    }

    private static Task<List<string?>> RecordedAsync(
        MusicHoarderDbContext db, WishlistSource source, System.Linq.Expressions.Expression<Func<WishlistItem, string?>> key) =>
        db.WishlistSourceTracks.IgnoreQueryFilters()
            .Where(t => t.WishlistSourceId == source.Id)
            .OrderBy(t => t.Position)
            .Select(t => t.WishlistItem)
            .Select(key)
            .ToListAsync();

    private static WishlistSource YouTubeSource(Guid owner, string playlistId) => new()
    {
        OwnerUserId = owner,
        SourceType = WishlistSourceType.YouTubePlaylist,
        YouTubePlaylistId = playlistId,
        Name = playlistId,
        CreatedAtUtc = DateTime.UtcNow,
    };

    private static DeezerCatalogTrack DeezerDetail(string id, string? isrc) =>
        new(id, "Title", "Artist", "Album", 2024, 1, 200_000, isrc);

    private static WishlistService CreateService(
        MusicHoarderDbContext db,
        ISpotifyApiService api,
        IDeezerCatalogService? deezer = null,
        ISpotifyIsrcResolver? resolver = null,
        IYouTubePlaylistReader? youTubePlaylists = null,
        IYouTubeMetadataResolver? youTubeVideos = null,
        ISpotifyPlaylistArchive? archive = null,
        MusicEnricherOptions? options = null) =>
        new(db, api, deezer ?? new FakeDeezerCatalogService(), archive ?? new FakeSpotifyPlaylistArchive(), resolver ?? new FakeSpotifyIsrcResolver(),
            youTubePlaylists ?? new FakeYouTubePlaylistReader(), youTubeVideos ?? new FakeYouTubeMetadataResolver(),
            Microsoft.Extensions.Options.Options.Create(options ?? new MusicEnricherOptions()), NullLogger<WishlistService>.Instance);

    private static SpotifyTrackItem Track(string id, string title, string? isrc = null) =>
        new(id, title, "Artist", "Album", null, 200_000, DateTime.UtcNow, isrc);

    private static MusicHoarderDbContext CreateDbContext(string? name = null)
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(name ?? Guid.NewGuid().ToString("N"))
            .Options;
        return new MusicHoarderDbContext(options);
    }

    private sealed class FakeSpotifyApi : ISpotifyApiService
    {
        public Task<ISpotifyLibraryWriter> BindLibraryAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public List<SpotifyTrackItem> LikedSongs { get; set; } = [];
        public List<SpotifyTrackItem> PlaylistTracks { get; set; } = [];
        public List<SpotifyPlaylistItem> Playlists { get; set; } = [];
        public bool PlaylistLookupFails { get; set; }

        public Task<SpotifyLikedSongsResponse> GetLikedSongsAsync(int offset = 0, int limit = 50, CancellationToken ct = default)
        {
            // Like the real parser: an entry with no id (an unavailable track) is sent but not listed.
            var entries = LikedSongs.Skip(offset).Take(limit).ToList();
            var page = entries.Where(t => !string.IsNullOrEmpty(t.SpotifyId)).ToList();
            return Task.FromResult(new SpotifyLikedSongsResponse(LikedSongs.Count, offset, limit, page, entries.Count));
        }

        public Task<SpotifyPlaylistsResponse> GetPlaylistsAsync(CancellationToken ct = default) =>
            Task.FromResult(new SpotifyPlaylistsResponse(Playlists));

        public Task<SpotifyPlaylistTracksResponse> GetPlaylistTracksAsync(string playlistId, int offset = 0, int limit = 50, CancellationToken ct = default)
        {
            var entries = PlaylistTracks.Skip(offset).Take(limit).ToList();
            var page = entries.Where(t => !string.IsNullOrEmpty(t.SpotifyId)).ToList();
            return Task.FromResult(new SpotifyPlaylistTracksResponse(PlaylistTracks.Count, offset, limit, page, entries.Count));
        }

        public Task<SpotifyPlaylistLookupResult> GetPlaylistAsync(string playlistId, CancellationToken ct = default)
        {
            if (PlaylistLookupFails)
                throw new HttpRequestException("Spotify answered 500", null, System.Net.HttpStatusCode.InternalServerError);
            var match = Playlists.FirstOrDefault(p => p.SpotifyId == playlistId);
            return Task.FromResult(match is null
                ? new SpotifyPlaylistLookupResult(false, null, true, "not found")
                : new SpotifyPlaylistLookupResult(true, match, false, null));
        }
    }
}
