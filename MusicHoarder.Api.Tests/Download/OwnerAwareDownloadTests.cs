using System.IO.Abstractions;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Chat;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Import;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Navidrome;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playback;
using MusicHoarder.Api.Scanner;
using MusicHoarder.Api.Soulseek;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Sync;
using MusicHoarder.Api.Tests.Artists;
using MusicHoarder.Api.Tests.Artwork;
using MusicHoarder.Api.Tests.Audio;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Deezer;
using MusicHoarder.Api.Tests.Discover;
using MusicHoarder.Api.Tests.Endpoints;
using MusicHoarder.Api.Tests.Import;
using MusicHoarder.Api.Tests.Library;
using MusicHoarder.Api.Tests.Persistence;
using MusicHoarder.Api.Tests.Sharing;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>
/// A request is downloaded into the library of the account that made it. Run against Postgres, where
/// the (owner, path) index, the capability flag test and the claim order behave as they do in production.
/// </summary>
public sealed class OwnerAwareDownloadTests : IDisposable
{
    private static readonly Guid LibraryOwnerId = WellKnownUsers.OwnerId;
    private static readonly Guid Member = TestUsers.FriendId;
    private static readonly string FixtureDir = Path.Combine(AppContext.BaseDirectory, "Fixtures");

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mh-owner-aware-{Guid.NewGuid():N}");

    private string Source => Path.Combine(_root, "source");
    private string Downloads => Path.Combine(_root, "downloads");
    private string Destination => Path.Combine(_root, "dest");

    public OwnerAwareDownloadTests()
    {
        Directory.CreateDirectory(Source);
        Directory.CreateDirectory(Downloads);
        Directory.CreateDirectory(Destination);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [PostgresFact]
    public async Task A_members_request_becomes_a_built_song_in_their_library_and_nobody_elses()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        var videos = new FakeMusicVideoDownloader();
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.AddRange(
                YouTubeItem(Member, "first", "silence.opus"),
                YouTubeItem(Member, "second", "silence.flac"));
            await db.SaveChangesAsync();
        }

        await using (var db = database.NewContext())
        {
            var round = await RunRoundAsync(db, options, videos: videos);
            Assert.Equal(new DownloadRoundResult(Processed: 2, DownloadedForLibraryOwner: 0, DownloadedForOthers: 2), round);
        }
        Assert.Empty(videos.Calls);

        await using (var db = database.NewContext())
        {
            var scan = await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false);
            Assert.Equal((2, 0, 0), (scan.TotalFiles, scan.NewFiles, scan.ChangedFiles));

            var songs = await db.Songs.IgnoreQueryFilters().ToListAsync();
            Assert.Equal(2, songs.Count);
            Assert.All(songs, s => Assert.Equal(Member, s.OwnerUserId));
            Assert.All(songs, s => Assert.Equal("Requested Artist", s.Artist));

            // What enrichment leaves behind for an upload it could not match with confidence, or at all.
            songs[0].EnrichmentStatus = EnrichmentStatus.NeedsReview;
            songs[1].EnrichmentStatus = EnrichmentStatus.Failed;
            await db.SaveChangesAsync();
        }

        var built = await HostedBuilder(database, options).ProcessNextBatchAsync(Guid.NewGuid());
        Assert.Equal((2, 0), (built.Done, built.Failed));

        await using var check = database.NewContext();
        var items = await check.WishlistItems.IgnoreQueryFilters().Include(w => w.DownloadedSong).ToListAsync();
        Assert.All(items, item =>
        {
            Assert.Equal(WishlistItemStatus.Downloaded, item.Status);
            Assert.NotNull(item.DownloadedSong);
            Assert.Equal(Member, item.DownloadedSong.OwnerUserId);
            Assert.Equal(item.DownloadedFilePath, item.DownloadedSong.SourcePath);
            Assert.True(item.DownloadedSong.IsBuilt);
            Assert.NotNull(item.DownloadedSong.AudioAssetId);
            Assert.Null(item.DownloadedSong.DestinationPath);
            Assert.True(File.Exists(item.DownloadedFilePath));
        });
        Assert.Equal(2, await check.AudioAssets.CountAsync());
        Assert.False(await check.Songs.IgnoreQueryFilters().AnyAsync(s => s.OwnerUserId == LibraryOwnerId));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Destination));

        // The two mirrors, switched on, offered the member's built songs as a build and a like offer them.
        var navidrome = new NavidromeLikeSyncChannel();
        var sync = new TrackSyncChannel();
        var navidromeEnqueuer = new NavidromeLikeEnqueuer(navidrome, new StaticOptionsMonitor<NavidromeOptions>(
            new NavidromeOptions { Enabled = true, BaseUrl = "https://navidrome.example", Username = "owner", Password = "secret" }));
        var syncEnqueuer = new TrackSyncEnqueuer(sync, new StaticOptionsMonitor<SyncOptions>(
            new SyncOptions { Mode = SyncMode.Push, RemoteBaseUrl = "https://remote.example", ApiKey = "key" }));
        foreach (var item in items)
        {
            navidromeEnqueuer.TryEnqueue(item.DownloadedSong!.Id, item.DownloadedSong.OwnerUserId);
            syncEnqueuer.TryEnqueue(item.DownloadedSong.Id, item.DownloadedSong.OwnerUserId);
        }
        Assert.False(navidrome.Reader.TryRead(out _));
        Assert.False(sync.Reader.TryRead(out _));
    }

    [PostgresFact]
    [Trait("Regression", "#851")]
    public async Task A_members_song_whose_enrichment_never_ends_still_reaches_their_library()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.Add(YouTubeItem(Member, "unidentified", "silence.opus"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
        }

        var fresh = await HostedBuilder(database, options).ProcessNextBatchAsync(Guid.NewGuid());
        Assert.Equal(0, fresh.TotalTracks);

        // Every enrichment provider off, or one throttled for good, leaves the song Pending indefinitely.
        await using (var db = database.NewContext())
        {
            var song = await db.Songs.IgnoreQueryFilters().SingleAsync();
            Assert.Equal(EnrichmentStatus.Pending, song.EnrichmentStatus);
            song.IndexedAtUtc = DateTime.UtcNow.AddDays(-1);
            await db.SaveChangesAsync();
        }

        var built = await HostedBuilder(database, options).ProcessNextBatchAsync(Guid.NewGuid());
        Assert.Equal((1, 0), (built.Done, built.Failed));

        await using var check = database.NewContext();
        var member = await check.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(Member, member.OwnerUserId);
        Assert.True(member.IsBuilt);
        Assert.NotNull(member.AudioAssetId);
        Assert.Equal(EnrichmentStatus.Pending, member.EnrichmentStatus);
    }

    [PostgresFact]
    public async Task A_member_subscribes_to_a_youtube_playlist_through_the_route_and_plays_what_it_downloads()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        var member = new CurrentUser(Member, "member@test.local", UserRole.Member, "Member", Capability.DownloadMusic | Capability.TrackListening);
        var libraryOwner = TestCurrentUserAccessor.OwnerUser;
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            var owned = ArtistTestKit.Song("Owned Already", "Library Owner's Album");
            owned.LibraryBuildStatus = LibraryBuildStatus.Done;
            owned.DestinationPath = "/library/Daft Punk/Library Owner's Album/Owned Already.flac";
            db.Songs.Add(owned);
            await db.SaveChangesAsync();
        }
        var libraryOwnersSongsBefore = await SongsJsonAsync(database, libraryOwner);

        // The playlist's two videos, each probed to the album that names the fixture the provider writes.
        var playlists = new FakeYouTubePlaylistReader();
        playlists.Playlists["PLroadtrip"] = FakeYouTubePlaylistReader.Playlist(
            "PLroadtrip", "Road trip", new YouTubePlaylistEntry("video000001", "One", 1_000), new YouTubePlaylistEntry("video000002", "Two", 1_000));
        var videos = new FakeYouTubeMetadataResolver();
        videos.Videos[ImportUrlParser.YouTubeWatchUrl("video000001")] = new YouTubeProbeResult("One", "Requested Artist", "silence.opus", 1_000, null);
        videos.Videos[ImportUrlParser.YouTubeWatchUrl("video000002")] = new YouTubeProbeResult("Two", "Requested Artist", "silence.flac", 1_000, null);

        // The library owner has paused downloads: a member's subscription must not undo that.
        var jobs = new JobManager();
        jobs.PauseStep(JobType.Download);
        void Services(IServiceCollection services)
        {
            services.AddSingleton(options);
            services.AddSingleton(jobs);
            services.AddScoped(_ => database.NewContextFor(member));
            services.AddScoped<IWishlistService>(scope => new WishlistService(
                scope.GetRequiredService<MusicHoarderDbContext>(),
                // Any call to Spotify throws: nothing here may reach the library owner's account.
                DispatchProxy.Create<ISpotifyApiService, InertServices.ThrowingProxy>(),
                new FakeDeezerCatalogService(), new FakeSpotifyPlaylistArchive(), new FakeSpotifyIsrcResolver(),
                playlists, videos, options, NullLogger<WishlistService>.Instance));
        }

        var subscribed = await RouteHarness.SendAsync(
            member, "POST", "/api/wishlist/sources", Services,
            new AddWishlistSourceRequest(Type: null, SourceType: "YouTubePlaylist", PlaylistId: null, DeezerPlaylistId: null, AutoSync: true, YouTubePlaylistId: "PLroadtrip"));

        Assert.Equal(StatusCodes.Status202Accepted, subscribed.Status);
        // The snapshot runs after the answer and wakes the worker once its tracks are on the wishlist.
        Assert.True(await jobs.DownloadWakes.WaitToReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.True(jobs.IsStepPaused(JobType.Download));
        Assert.False(jobs.DownloadTriggers.TryRead(out _));

        await using (var db = database.NewContext())
        {
            var round = await RunRoundAsync(db, options);
            Assert.Equal(new DownloadRoundResult(Processed: 2, DownloadedForLibraryOwner: 0, DownloadedForOthers: 2), round);
        }
        await using (var db = database.NewContext())
        {
            var songs = await db.Songs.IgnoreQueryFilters().Where(s => s.OwnerUserId == Member).ToListAsync();
            Assert.Equal(2, songs.Count);
            foreach (var song in songs)
                song.EnrichmentStatus = EnrichmentStatus.Matched;
            await db.SaveChangesAsync();
        }
        var built = await HostedBuilder(database, options).ProcessNextBatchAsync(Guid.NewGuid());
        Assert.Equal((2, 0), (built.Done, built.Failed));

        using var mine = JsonDocument.Parse(await SongsJsonAsync(database, member));
        var rows = mine.RootElement.GetProperty("songs").EnumerateArray().ToList();
        Assert.Equal(["One", "Two"], rows.Select(r => r.GetProperty("title").GetString()).Order());
        Assert.All(rows, row => Assert.True(row.GetProperty("isBuilt").GetBoolean()));
        Assert.DoesNotContain(_root.Replace('\\', '/'), mine.RootElement.GetRawText());

        await using (var db = database.NewContextFor(member))
        {
            foreach (var row in rows)
            {
                var stream = await SongsEndpoints.StreamSong(
                    row.GetProperty("id").GetInt32(), null, db, TestLibraryScope.For(member), new FakePcmDecoder(), default);
                await using var audio = Assert.IsType<FileStreamHttpResult>(stream).FileStream;
                Assert.True(audio.Length > 0);
            }
        }

        var wishlist = await RouteHarness.SendAsync(member, "GET", "/api/wishlist", Services);
        var items = wishlist.Body!.Value.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.All(items, item =>
        {
            Assert.Equal(nameof(WishlistItemStatus.Downloaded), item.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, item.GetProperty("downloadedFilePath").ValueKind);
        });

        // The library owner: the same songs list, no file in their destination tree, and no mirror
        // takes a member's song when a build or a like offers it.
        Assert.Equal(libraryOwnersSongsBefore, await SongsJsonAsync(database, libraryOwner));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Destination));
        var navidrome = new NavidromeLikeSyncChannel();
        var sync = new TrackSyncChannel();
        var navidromeEnqueuer = new NavidromeLikeEnqueuer(navidrome, new StaticOptionsMonitor<NavidromeOptions>(
            new NavidromeOptions { Enabled = true, BaseUrl = "https://navidrome.example", Username = "owner", Password = "secret" }));
        var syncEnqueuer = new TrackSyncEnqueuer(sync, new StaticOptionsMonitor<SyncOptions>(
            new SyncOptions { Mode = SyncMode.Push, RemoteBaseUrl = "https://remote.example", ApiKey = "key" }));
        foreach (var row in rows)
        {
            navidromeEnqueuer.TryEnqueue(row.GetProperty("id").GetInt32(), Member);
            syncEnqueuer.TryEnqueue(row.GetProperty("id").GetInt32(), Member);
        }
        Assert.False(navidrome.Reader.TryRead(out _));
        Assert.False(sync.Reader.TryRead(out _));
        Assert.True(jobs.IsStepPaused(JobType.Download));
    }

    [PostgresFact]
    public async Task The_same_bytes_for_the_library_owner_and_a_member_are_two_songs_on_one_file()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.Add(YouTubeItem(Member, "shared", "silence.opus"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
            await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false);
        }

        await using (var db = database.NewContext())
        {
            Assert.Equal(Member, (await db.Songs.IgnoreQueryFilters().SingleAsync()).OwnerUserId);

            db.WishlistItems.Add(YouTubeItem(LibraryOwnerId, "shared", "silence.opus"));
            await db.SaveChangesAsync();
            var round = await RunRoundAsync(db, options);
            Assert.Equal(1, round.DownloadedForLibraryOwner);

            var scan = await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false);
            Assert.Equal(1, scan.NewFiles);
        }

        await using var check = database.NewContext();
        var songs = await check.Songs.IgnoreQueryFilters().OrderBy(s => s.Id).ToListAsync();
        Assert.Equal([Member, LibraryOwnerId], songs.Select(s => s.OwnerUserId));
        Assert.Single(songs.Select(s => s.SourcePath).Distinct());
        Assert.Single(await check.AudioAssets.ToListAsync());
        Assert.Single(Directory.EnumerateFiles(Path.Combine(Downloads, "content"), "*", SearchOption.AllDirectories));
        Assert.All(
            await check.WishlistItems.IgnoreQueryFilters().Include(w => w.DownloadedSong).ToListAsync(),
            item => Assert.Equal(item.OwnerUserId, item.DownloadedSong!.OwnerUserId));
    }

    [PostgresFact]
    public async Task Two_of_a_members_requests_for_the_same_bytes_share_one_song()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.AddRange(
                YouTubeItem(Member, "same", "silence.opus", videoId: "one"),
                YouTubeItem(Member, "same", "silence.opus", videoId: "two"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
        }

        await using var check = database.NewContext();
        var song = await check.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.All(
            await check.WishlistItems.IgnoreQueryFilters().ToListAsync(),
            item => Assert.Equal(song.Id, item.DownloadedSongId));
    }

    [PostgresFact]
    public async Task Album_fills_downloaded_for_another_account_are_marked_so_in_the_save_that_records_them()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.AddRange(
                YouTubeItem(Member, "fill", "silence.opus", WishlistItemOrigin.AlbumCompletion, videoId: "fill-1"),
                YouTubeItem(Member, "fill", "silence.opus", WishlistItemOrigin.AlbumCompletion, videoId: "fill-2"));
            await db.SaveChangesAsync();
        }

        await using (var db = database.NewContext(null, new FailingSavesAfterSongCreation()))
            await Record.ExceptionAsync(() => Processor(options).ProcessRoundAsync(db, [Member], 0, default));

        await using (var db = database.NewContext())
        {
            db.WishlistItems.Add(YouTubeItem(Member, "asked", "silence.flac", videoId: "asked"));
            await db.SaveChangesAsync();
        }

        await using (var db = database.NewContext(null, new FailingSavesAfterSongCreation()))
            await Record.ExceptionAsync(() => Processor(options).ProcessRoundAsync(db, [Member], 0, default));

        await using var check = database.NewContext();
        var songs = await check.Songs.IgnoreQueryFilters().ToDictionaryAsync(s => s.Extension, s => s.AcquisitionIntent);
        Assert.Equal(SongAcquisitionIntent.AlbumFill, songs[".opus"]);
        Assert.Equal(SongAcquisitionIntent.Explicit, songs[".flac"]);
    }

    [PostgresFact]
    public async Task An_album_fill_asked_for_again_by_the_member_becomes_one_of_their_chosen_songs()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.Add(YouTubeItem(Member, "fill", "silence.opus", WishlistItemOrigin.AlbumCompletion, videoId: "one"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
            Assert.Equal(SongAcquisitionIntent.AlbumFill, (await db.Songs.IgnoreQueryFilters().SingleAsync()).AcquisitionIntent);

            db.WishlistItems.Add(YouTubeItem(Member, "fill", "silence.opus", videoId: "two"));
            db.WishlistItems.Add(YouTubeItem(Member, "fill", "silence.opus", WishlistItemOrigin.AlbumCompletion, videoId: "three"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
        }

        await using var check = database.NewContext();
        Assert.Equal(SongAcquisitionIntent.Explicit, (await check.Songs.IgnoreQueryFilters().SingleAsync()).AcquisitionIntent);
    }

    [PostgresFact]
    public async Task A_song_the_member_removed_comes_back_as_theirs_when_they_ask_for_it_again()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        int removedId;
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.Add(YouTubeItem(Member, "again", "silence.opus", videoId: "one"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);

            var song = await db.Songs.IgnoreQueryFilters().SingleAsync();
            song.SoftDelete();
            removedId = song.Id;
            await db.SaveChangesAsync();
        }

        await using (var db = database.NewContext())
        {
            // While it is removed the file is still theirs: a scan does not hand it to the library owner.
            var scan = await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false);
            Assert.Equal((1, 0), (scan.TotalFiles, scan.NewFiles));

            db.WishlistItems.Add(YouTubeItem(Member, "again", "silence.opus", videoId: "two"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
        }

        await using var check = database.NewContext();
        var revived = await check.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal((removedId, Member), (revived.Id, revived.OwnerUserId));
        Assert.Null(revived.DeletedAtUtc);
        Assert.All(
            await check.WishlistItems.IgnoreQueryFilters().ToListAsync(),
            item => Assert.Equal(removedId, item.DownloadedSongId));
    }

    [PostgresFact]
    public async Task A_removed_song_asked_for_again_is_fingerprinted_and_built_again()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.Add(YouTubeItem(Member, "again", "silence.opus", videoId: "one"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);

            var song = await db.Songs.IgnoreQueryFilters().SingleAsync();
            song.EnrichmentStatus = EnrichmentStatus.Failed;
            song.MarkFingerprintFailed("fpcalc failed");
            song.LibraryBuildStatus = LibraryBuildStatus.Failed;
            song.LibraryBuildAttempts = options.Value.MaxLibraryBuildAttempts;
            song.SoftDelete();
            db.WishlistItems.Add(YouTubeItem(Member, "again", "silence.opus", videoId: "two"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
        }

        await using var check = database.NewContext();
        var revived = await check.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Null(revived.DeletedAtUtc);
        Assert.Null(revived.FingerprintError);
        Assert.Contains(
            revived.Id,
            await LibraryBuildQuery.BuildCandidates(
                    check.Songs.IgnoreQueryFilters(), lyricsWaitCutoff: null, options.Value.MaxLibraryBuildAttempts,
                    hostedStorage: true)
                .Select(s => s.Id)
                .ToListAsync());
    }

    [PostgresFact]
    public async Task A_member_download_that_cannot_be_read_is_dropped_in_staging_and_never_stored()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.Add(YouTubeItem(Member, "unreadable", "silence.opus"));
            await db.SaveChangesAsync();
            var rows = new DownloadedSongRows(new UnreadableScanner(), new CoverArtResolver(new FileSystem(), new TagLibEmbeddedPictureReader(NullLogger<TagLibEmbeddedPictureReader>.Instance)));
            await Processor(options, rows: rows).ProcessRoundAsync(db, [Member], 0, default);
        }

        await using (var db = database.NewContext())
        {
            var scan = await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false);
            Assert.Equal(0, scan.TotalFiles);
        }

        await using var check = database.NewContext();
        var item = await check.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal((WishlistItemStatus.Failed, "The downloaded file could not be read."), (item.Status, item.LastError));
        Assert.Empty(await check.AudioAssets.ToListAsync());
        Assert.Empty(await check.Songs.IgnoreQueryFilters().ToListAsync());
        Assert.Empty(Directory.EnumerateFiles(Downloads, "*", SearchOption.AllDirectories));
    }

    [PostgresFact]
    public async Task A_member_download_whose_save_fails_never_reaches_a_scan()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.Add(YouTubeItem(Member, "lost", "silence.opus"));
            await db.SaveChangesAsync();
        }

        await using (var db = database.NewContext(null, new OnStoringSave(() => throw new DbUpdateException("the save failed"))))
            await Assert.ThrowsAsync<DbUpdateException>(() => Processor(options).ProcessRoundAsync(db, [Member], 0, default));

        // The stored copy stays parked under a hidden name until recovery sweeps it.
        await using (var db = database.NewContext())
            Assert.Equal(0, (await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false)).TotalFiles);
        await using var check = database.NewContext();
        Assert.Empty(await check.AudioAssets.ToListAsync());
        Assert.Empty(await check.Songs.IgnoreQueryFilters().ToListAsync());
    }

    [PostgresFact]
    public async Task A_member_download_whose_file_never_comes_into_place_leaves_no_song_behind()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.Add(YouTubeItem(Member, "vanished", "silence.opus"));
            await db.SaveChangesAsync();
        }

        await using (var db = database.NewContext(null, new LosesParkedFilesAfterStoring(Downloads)))
            await Processor(options).ProcessRoundAsync(db, [Member], 0, default);

        await using var check = database.NewContext();
        var item = await check.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal((WishlistItemStatus.Failed, null), (item.Status, item.DownloadedSongId));
        Assert.Empty(await check.Songs.IgnoreQueryFilters().ToListAsync());
    }

    [PostgresFact]
    public async Task A_member_download_whose_save_committed_but_reported_failure_keeps_its_stored_file()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.Add(YouTubeItem(Member, "committed", "silence.opus"));
            await db.SaveChangesAsync();
        }

        await using (var db = database.NewContext(null, new LostCommitAcknowledgement()))
            await Assert.ThrowsAsync<DbUpdateException>(() => Processor(options).ProcessRoundAsync(db, [Member], 0, default));
        // Before recovery publishes the parked file, no member song row exists yet (so downstream
        // workers cannot fail on a missing path), while the committed Downloading claim holds the file.
        await using (var mid = database.NewContext())
        {
            Assert.Empty(await mid.Songs.IgnoreQueryFilters().ToListAsync());
            var midItem = await mid.WishlistItems.IgnoreQueryFilters().SingleAsync();
            Assert.Equal(WishlistItemStatus.Downloading, midItem.Status);
            Assert.NotNull(midItem.DownloadedFilePath);
            Assert.False(File.Exists(midItem.DownloadedFilePath));
        }

        // The file stays parked until the worker's recovery pass publishes it and writes the member's row.
        await using (var db = database.NewContext())
            Assert.Equal(1, await Processor(options).RecoverParkedDownloadsAsync(db, default));

        await using var check = database.NewContext();
        var item = await check.WishlistItems.IgnoreQueryFilters().Include(w => w.DownloadedSong).SingleAsync();
        Assert.Equal(WishlistItemStatus.Downloaded, item.Status);
        Assert.Equal(Member, item.DownloadedSong!.OwnerUserId);
        Assert.Equal(item.DownloadedFilePath, (await check.AudioAssets.SingleAsync()).StoragePath);
        Assert.True(File.Exists(item.DownloadedFilePath));
    }

    [PostgresFact]
    public async Task Recovery_fails_a_committed_member_download_whose_parked_file_vanished()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.Add(YouTubeItem(Member, "vanished-after-ack", "silence.opus"));
            await db.SaveChangesAsync();
        }

        await using (var db = database.NewContext(null, new LostCommitAcknowledgement()))
            await Assert.ThrowsAsync<DbUpdateException>(() => Processor(options).ProcessRoundAsync(db, [Member], 0, default));

        // Simulate the parked .part file disappearing before recovery runs.
        foreach (var file in Directory.EnumerateFiles(Downloads, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
            File.Delete(file);

        await using (var db = database.NewContext())
            Assert.Equal(0, await Processor(options).RecoverParkedDownloadsAsync(db, default));

        await using var check = database.NewContext();
        var item = await check.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal((WishlistItemStatus.Failed, null, null), (item.Status, item.DownloadedFilePath, item.DownloadedSongId));
        Assert.NotNull(item.NextAttemptAtUtc);
        Assert.Empty(await check.Songs.IgnoreQueryFilters().ToListAsync());
    }

    [PostgresFact]
    public async Task The_library_owners_same_file_retry_revives_their_song_while_a_member_holds_the_bytes()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.AddRange(
                YouTubeItem(LibraryOwnerId, "shared", "silence.opus", videoId: "owner-1"),
                YouTubeItem(Member, "shared", "silence.opus", videoId: "member-1"));
            await db.SaveChangesAsync();

            await RunRoundAsync(db, options);
            await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false);
            await Processor(options).LinkDownloadedItemsAsync(db, LibraryOwnerId, default);

            var ownerSong = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.OwnerUserId == LibraryOwnerId);
            ownerSong.SoftDelete();
            var ownerItem = await db.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.OwnerUserId == LibraryOwnerId);
            // Manual retry keeps DownloadedSongId pointing at the removed song until the retry succeeds.
            ownerItem.Requeue(DateTime.UtcNow);
            await db.SaveChangesAsync();

            await RunRoundAsync(db, options);
            await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false);
            await Processor(options).LinkDownloadedItemsAsync(db, LibraryOwnerId, default);
        }

        await using var check = database.NewContext();
        var revived = await check.Songs.IgnoreQueryFilters().SingleAsync(s => s.OwnerUserId == LibraryOwnerId);
        Assert.Null(revived.DeletedAtUtc);
        var linked = await check.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.OwnerUserId == LibraryOwnerId);
        Assert.Equal(revived.Id, linked.DownloadedSongId);
    }

    [PostgresFact]
    public async Task The_library_owners_removed_song_comes_back_from_the_scan_though_a_member_holds_the_bytes()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        int ownerSongId;
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.AddRange(
                YouTubeItem(LibraryOwnerId, "shared", "silence.opus"),
                YouTubeItem(Member, "shared", "silence.opus"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
            await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false);

            // A bare soft delete, or a scan that missed the file, is undone by the next scan that finds
            // the file. A member holding the same bytes must not make it stick.
            var ownerSong = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.OwnerUserId == LibraryOwnerId);
            ownerSongId = ownerSong.Id;
            ownerSong.SoftDelete();
            await db.SaveChangesAsync();

            await Processor(options).LinkDownloadedItemsAsync(db, LibraryOwnerId, default);
            await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false);
        }

        await using var check = database.NewContext();
        var revived = await check.Songs.IgnoreQueryFilters().SingleAsync(s => s.OwnerUserId == LibraryOwnerId);
        Assert.Equal(ownerSongId, revived.Id);
        Assert.Null(revived.DeletedAtUtc);
        var item = await check.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.OwnerUserId == LibraryOwnerId);
        Assert.Equal(ownerSongId, item.DownloadedSongId);
    }

    [PostgresFact]
    public async Task An_upgraded_song_removed_later_never_gives_the_library_owner_the_old_file_a_member_still_holds()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        string sharedPath;
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.AddRange(
                YouTubeItem(LibraryOwnerId, "shared", "silence.opus"),
                YouTubeItem(Member, "shared", "silence.opus"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
            await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false);

            var target = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.OwnerUserId == LibraryOwnerId);
            sharedPath = target.SourcePath;
            var better = Path.Combine(Downloads, "upgrades", "silence.flac");
            Directory.CreateDirectory(Path.GetDirectoryName(better)!);
            File.Copy(Path.Combine(FixtureDir, "silence.flac"), better);
            db.UpgradeRequests.Add(new UpgradeRequest
            {
                SongId = target.Id,
                OwnerUserId = LibraryOwnerId,
                Status = UpgradeRequestStatus.AwaitingIngest,
                DownloadedFilePath = better.Replace('\\', '/'),
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
            await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false);
            var provisional = await db.Songs.IgnoreQueryFilters()
                .SingleAsync(s => s.OwnerUserId == LibraryOwnerId && s.Extension == ".flac");
            provisional.Fingerprint = "fingerprinted";
            await db.SaveChangesAsync();

            Assert.Equal(1, await UpgradeMerge(db, options).SweepAsync(default));
            Assert.Equal(UpgradeRequestStatus.Completed, (await db.UpgradeRequests.SingleAsync()).Status);
            Assert.True(File.Exists(sharedPath), "the member still plays the old file");

            var upgradedTarget = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == target.Id);
            upgradedTarget.SoftDelete();
            Assert.Equal(1, await db.SaveChangesAsync());
            await Processor(options).LinkDownloadedItemsAsync(db, LibraryOwnerId, default);
            await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false);
        }

        await using var check = database.NewContext();
        var onShared = await check.Songs.IgnoreQueryFilters().Where(s => s.SourcePath == sharedPath).ToListAsync();
        Assert.DoesNotContain(onShared, s => s.OwnerUserId == LibraryOwnerId);
        Assert.Contains(onShared, s => s.OwnerUserId == Member && s.DeletedAtUtc == null);
        var upgraded = await check.Songs.IgnoreQueryFilters().SingleAsync(s => s.OwnerUserId == LibraryOwnerId);
        var request = await check.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.OwnerUserId == LibraryOwnerId);
        Assert.Equal(upgraded.SourcePath, request.DownloadedFilePath);
        Assert.Equal(upgraded.Id, request.DownloadedSongId);
    }

    [PostgresFact]
    public async Task A_request_for_the_same_file_saved_while_a_removal_waits_for_the_claim_is_parked_with_the_rest()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        int songId;
        string path;
        await using (var db = database.NewContext())
        {
            db.WishlistItems.Add(YouTubeItem(LibraryOwnerId, "wrong", "silence.opus", videoId: "owner-1"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
            await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false);
            var song = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.OwnerUserId == LibraryOwnerId);
            (songId, path) = (song.Id, song.SourcePath);
        }

        var requestsRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var reportDb = database.NewContext(null, new OnReading("WishlistItems", requestsRead));
        Task<SongReportResult> removal;
        int late;
        // Held as the download worker holds it from storing a file until the save that records its request.
        using (await AudioAssetRegistry.ClaimAsync(default))
        {
            removal = ReportService(reportDb, options).ReportAsync(
                LibraryOwnerId, songId, SongReportReason.WrongSong, null, remove: true, default);
            await Task.WhenAny(requestsRead.Task, Task.Delay(TimeSpan.FromSeconds(3)));

            await using var worker = database.NewContext();
            var finished = YouTubeItem(LibraryOwnerId, "wrong", "silence.opus", videoId: "owner-2");
            finished.Status = WishlistItemStatus.Downloaded;
            finished.DownloadedFilePath = path;
            worker.WishlistItems.Add(finished);
            await worker.SaveChangesAsync();
            late = finished.Id;
        }

        Assert.Equal(SongReportOutcome.Reported, (await removal).Outcome);
        await using var check = database.NewContext();
        var parked = await check.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.Id == late);
        Assert.Equal(WishlistItemStatus.Failed, parked.Status);
        Assert.Null(parked.DownloadedFilePath);
    }

    [PostgresFact]
    public async Task A_song_the_library_owner_reported_away_stays_removed_when_a_member_stores_the_same_bytes()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        int removedId;
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.Add(YouTubeItem(LibraryOwnerId, "wrong", "silence.opus", videoId: "owner-1"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
            await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false);

            // A second request lands on the same stored file before the worker links it to the song.
            db.WishlistItems.Add(YouTubeItem(LibraryOwnerId, "wrong", "silence.opus", videoId: "owner-2"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
            Assert.Equal(2, await db.WishlistItems.IgnoreQueryFilters()
                .CountAsync(w => w.OwnerUserId == LibraryOwnerId && w.Status == WishlistItemStatus.Downloaded));

            removedId = (await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.OwnerUserId == LibraryOwnerId)).Id;
            var report = await ReportService(db, options).ReportAsync(
                LibraryOwnerId, removedId, SongReportReason.WrongSong, null, remove: true, default);
            Assert.Equal(SongReportOutcome.Reported, report.Outcome);

            db.WishlistItems.Add(YouTubeItem(Member, "wrong", "silence.opus", videoId: "member-1"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
            await Processor(options).LinkDownloadedItemsAsync(db, LibraryOwnerId, default);
            await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false);
        }

        await using var check = database.NewContext();
        Assert.NotNull((await check.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == removedId)).DeletedAtUtc);
        Assert.DoesNotContain(
            await check.Songs.IgnoreQueryFilters().Where(s => s.DeletedAtUtc == null).ToListAsync(),
            s => s.OwnerUserId == LibraryOwnerId);
    }

    [PostgresFact]
    public async Task A_download_remembers_that_it_came_from_the_provider_somebody_picked()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        await using var db = database.NewContext();
        db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
        // "fake" is the only provider; one that was picked but did not deliver does not count.
        foreach (var owner in new[] { LibraryOwnerId, Member })
            foreach (var (picked, n) in new[] { "Fake", "another", null }.Select((p, n) => (p, n)))
            {
                var item = YouTubeItem(owner, $"{picked ?? "none"}", n switch { 0 => "silence.opus", 1 => "silence.flac", _ => "silence.mp3" });
                item.PreferredDownloadProvider = picked;
                db.WishlistItems.Add(item);
            }
        await db.SaveChangesAsync();

        await RunRoundAsync(db, options);

        db.ChangeTracker.Clear();
        var items = await db.WishlistItems.IgnoreQueryFilters().ToListAsync();
        Assert.Equal(6, items.Count);
        Assert.All(items, i => Assert.Equal((WishlistItemStatus.Downloaded, null, i.Title == "Fake"),
            (i.Status, i.PreferredDownloadProvider, i.DownloadedFromPickedProvider)));
    }

    [PostgresFact]
    public async Task A_scan_skips_a_members_published_file_before_their_song_row_is_written()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.Add(YouTubeItem(Member, "published-mid-crash", "silence.opus"));
            await db.SaveChangesAsync();
        }

        // Crash right after PublishParked before Save #2 writes the member's SongMetadata row.
        await using (var db = database.NewContext(null, new FailingSavesAfterStoring()))
            await Assert.ThrowsAsync<DbUpdateException>(() => Processor(options).ProcessRoundAsync(db, [Member], 0, default));

        // The file is published on disk, no member song row exists yet, and a scan must not hand it to the owner.
        await using (var db = database.NewContext())
        {
            await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false);
            Assert.Empty(await db.Songs.IgnoreQueryFilters().ToListAsync());
            Assert.Equal(1, await Processor(options).RecoverParkedDownloadsAsync(db, default));
        }

        await using var check = database.NewContext();
        var song = await check.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(Member, song.OwnerUserId);
    }

    [PostgresTheory]
    [InlineData(StorageMode.Hosted)]
    [InlineData(StorageMode.Folders)]
    public async Task A_deleted_accounts_unfinished_download_becomes_nobodys_song(StorageMode mode)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(mode);
        var file = Path.Combine(Downloads, "unfinished.opus");
        File.Copy(Path.Combine(FixtureDir, "silence.opus"), file);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            var item = YouTubeItem(Member, "unfinished", "silence.opus");
            (item.Status, item.DownloadedFilePath) = (WishlistItemStatus.Downloading, file);
            db.WishlistItems.Add(item);
            await db.SaveChangesAsync();
        }

        await DeleteAccountAsync(database, Member);
        await using (var db = database.NewContext())
            await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false);

        await using var check = database.NewContext();
        Assert.Empty(await check.Songs.IgnoreQueryFilters().Where(s => s.DeletedAtUtc == null).ToListAsync());
    }

    [PostgresFact]
    public async Task Recovery_finishes_the_others_downloads_when_an_account_is_deleted_meanwhile()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Folders);
        var members = new[] { Member, TestUsers.SecondFriendId };
        await using (var db = database.NewContext())
        {
            foreach (var member in members)
            {
                var file = Path.Combine(Downloads, $"{member:N}.opus");
                File.Copy(Path.Combine(FixtureDir, "silence.opus"), file);
                db.Users.Add(DownloadOwnersTests.Account(member, UserRole.Member, Capability.DownloadMusic));
                var item = YouTubeItem(member, "unfinished", "silence.opus");
                (item.Status, item.DownloadedFilePath) = (WishlistItemStatus.Downloading, file);
                db.WishlistItems.Add(item);
            }
            await db.SaveChangesAsync();
        }

        await using (var db = database.NewContext(null, new RunOnceBefore("INSERT INTO \"Songs\"", () => DeleteAccountAsync(database, Member))))
            await Processor(options).RecoverParkedDownloadsAsync(db, default);

        await using var check = database.NewContext();
        var left = await check.WishlistItems.IgnoreQueryFilters().Include(w => w.DownloadedSong).SingleAsync();
        Assert.Equal((TestUsers.SecondFriendId, WishlistItemStatus.Downloaded), (left.OwnerUserId, left.Status));
        Assert.Equal(TestUsers.SecondFriendId, left.DownloadedSong!.OwnerUserId);
        Assert.Equal(left.DownloadedSongId, (await check.Songs.IgnoreQueryFilters().SingleAsync(s => s.DeletedAtUtc == null)).Id);
    }

    private static async Task DeleteAccountAsync(PostgresTestDatabase database, Guid userId)
    {
        await using var services = new ServiceCollection().AddScoped(_ => database.NewContext()).BuildServiceProvider();
        var playback = new PlaybackCoordinator(
            new EfPlaybackSessionStore(services.GetRequiredService<IServiceScopeFactory>()), TimeProvider.System,
            NullLogger<PlaybackCoordinator>.Instance);
        await using var db = database.NewContext();
        var outcome = await new AccountEraser(db, new NoOpAuthService(), playback, new ChatHub(), TimeProvider.System)
            .EraseAsync(userId, LibraryOwnerId, requested: false, default);
        Assert.Equal(AccountEraseResult.Erased, outcome.Result);
    }

    [PostgresFact]
    public async Task Recovery_brings_no_song_back_for_a_request_a_report_took_away_meanwhile()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.Add(YouTubeItem(Member, "reported-mid-recovery", "silence.opus"));
            await db.SaveChangesAsync();
        }
        await using (var db = database.NewContext(null, new FailingSavesAfterStoring()))
            await Assert.ThrowsAsync<DbUpdateException>(() => Processor(options).ProcessRoundAsync(db, [Member], 0, default));

        var requestsRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var recoveryDb = database.NewContext(null, new OnReading("WishlistItems", requestsRead));
        Task<int> recovery;
        using (await AudioAssetRegistry.ClaimAsync(default))
        {
            recovery = Processor(options).RecoverParkedDownloadsAsync(recoveryDb, default);
            await requestsRead.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await using var report = database.NewContext();
            await report.WishlistItems.IgnoreQueryFilters().ExecuteUpdateAsync(u => u
                .SetProperty(w => w.Status, WishlistItemStatus.Failed)
                .SetProperty(w => w.DownloadedFilePath, (string?)null));
        }

        Assert.Equal(0, await recovery);
        await using var check = database.NewContext();
        Assert.Equal(WishlistItemStatus.Failed, (await check.WishlistItems.IgnoreQueryFilters().SingleAsync()).Status);
        Assert.Empty(await check.Songs.IgnoreQueryFilters().ToListAsync());
    }

    [PostgresFact]
    public async Task A_download_of_bytes_whose_asset_was_purged_and_whose_save_fails_never_publishes_its_file()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        string stored;
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.Add(YouTubeItem(Member, "lost", "silence.opus", videoId: "one"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
            stored = await PurgeTheStoredFileAsync(db);
            db.WishlistItems.Add(YouTubeItem(Member, "lost", "silence.opus", videoId: "two"));
            await db.SaveChangesAsync();
        }

        await using (var db = database.NewContext(null, new OnStoringSave(() => throw new DbUpdateException("the save failed"))))
            await Assert.ThrowsAsync<DbUpdateException>(() => Processor(options).ProcessRoundAsync(db, [Member], 0, default));

        Assert.False(File.Exists(stored));
        await using var check = database.NewContext();
        Assert.NotNull((await check.AudioAssets.SingleAsync()).PurgedAtUtc);
    }

    [PostgresFact]
    public async Task The_library_owners_download_of_bytes_whose_asset_was_purged_is_scanned_into_their_library()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        await using (var db = database.NewContext())
        {
            db.WishlistItems.Add(YouTubeItem(LibraryOwnerId, "back", "silence.opus", videoId: "one"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
            await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false);
            await PurgeTheStoredFileAsync(db);
            db.WishlistItems.Add(YouTubeItem(LibraryOwnerId, "back", "silence.opus", videoId: "two"));
            await db.SaveChangesAsync();
        }

        await using (var db = database.NewContext())
        {
            Assert.Equal(1, (await RunRoundAsync(db, options)).DownloadedForLibraryOwner);
            Assert.Equal(1, (await Index(db, options).IndexAsync(Guid.NewGuid(), Downloads, reportProgress: false)).NewFiles);
            await Processor(options).LinkDownloadedItemsAsync(db, LibraryOwnerId, default);
        }

        await using var check = database.NewContext();
        var asset = await check.AudioAssets.SingleAsync();
        Assert.Null(asset.PurgedAtUtc);
        var song = await check.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal((LibraryOwnerId, asset.StoragePath, null), (song.OwnerUserId, song.SourcePath, song.DeletedAtUtc));
        Assert.All(
            await check.WishlistItems.IgnoreQueryFilters().ToListAsync(),
            item => Assert.Equal(song.Id, item.DownloadedSongId));
    }

    [PostgresFact]
    public async Task A_member_download_cancelled_while_it_is_being_recorded_is_still_recorded_as_theirs()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.Add(YouTubeItem(Member, "kept", "silence.opus"));
            await db.SaveChangesAsync();
        }

        using var cancel = new CancellationTokenSource();
        await using (var db = database.NewContext(null, new OnStoringSave(cancel.Cancel)))
            await Processor(options).ProcessRoundAsync(db, [Member], 0, cancel.Token);

        Assert.True(cancel.IsCancellationRequested);
        await using var check = database.NewContext();
        var item = await check.WishlistItems.IgnoreQueryFilters().Include(w => w.DownloadedSong).SingleAsync();
        Assert.Equal(WishlistItemStatus.Downloaded, item.Status);
        Assert.Equal(Member, item.DownloadedSong!.OwnerUserId);
        Assert.Equal(item.DownloadedFilePath, (await check.AudioAssets.SingleAsync()).StoragePath);
        Assert.True(File.Exists(item.DownloadedFilePath));
    }

    [PostgresFact]
    public async Task One_round_takes_an_equal_share_from_each_account_in_each_accounts_own_order()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted, batchSize: 4);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            foreach (var owner in new[] { LibraryOwnerId, Member })
            {
                // Added lowest priority first, so only the claim order can put the asked-for ones in front.
                db.WishlistItems.AddRange(
                    YouTubeItem(owner, "fill", "silence.opus", WishlistItemOrigin.AlbumCompletion),
                    YouTubeItem(owner, "follow", "silence.opus", WishlistItemOrigin.ArtistMonitor),
                    YouTubeItem(owner, "asked-1", "silence.opus"),
                    YouTubeItem(owner, "asked-2", "silence.opus", WishlistItemOrigin.ArtistRequest),
                    YouTubeItem(owner, "asked-3", "silence.opus"));
            }
            await db.SaveChangesAsync();
        }

        var requested = new List<string>();
        await using (var db = database.NewContext())
        {
            var first = await RunRoundAsync(db, options, round: 0, onRequest: req => { lock (requested) requested.Add(req.Title); });
            Assert.Equal(new DownloadRoundResult(4, 2, 2), first);
        }

        await using (var db = database.NewContext())
        {
            var claimed = await db.WishlistItems.IgnoreQueryFilters()
                .Where(w => w.Status == WishlistItemStatus.Downloaded)
                .Select(w => new { w.OwnerUserId, w.Title })
                .ToListAsync();
            foreach (var owner in new[] { LibraryOwnerId, Member })
                Assert.Equal(["asked-1", "asked-2"], claimed.Where(c => c.OwnerUserId == owner).Select(c => c.Title).Order());
            Assert.Equal(6, await db.WishlistItems.IgnoreQueryFilters().CountAsync(w => w.Status == WishlistItemStatus.Pending));

            // The next two rounds finish each account's asks, then its follow, before any album fill.
            await RunRoundAsync(db, options, round: 1);
            Assert.Equal(
                ["fill", "fill"],
                await db.WishlistItems.IgnoreQueryFilters()
                    .Where(w => w.Status == WishlistItemStatus.Pending).Select(w => w.Title).ToListAsync());
        }
    }

    [Fact]
    public void Each_round_starts_one_account_further_along()
    {
        var owners = new[] { (LibraryOwnerId, 9), (Member, 9), (TestUsers.SecondFriendId, 9) };

        Assert.Equal(
            [(LibraryOwnerId, 2), (Member, 2), (TestUsers.SecondFriendId, 1)],
            DownloadRotation.Shares(owners, batchSize: 5, round: 0));
        Assert.Equal(
            [(Member, 2), (TestUsers.SecondFriendId, 2), (LibraryOwnerId, 1)],
            DownloadRotation.Shares(owners, batchSize: 5, round: 1));
        Assert.Equal(
            [(LibraryOwnerId, 2), (Member, 2), (TestUsers.SecondFriendId, 1)],
            DownloadRotation.Shares(owners, batchSize: 5, round: 3));
    }

    [Fact]
    public void Accounts_with_nothing_to_claim_leave_the_batch_to_those_that_have()
    {
        var idle = Enumerable.Range(0, 19).Select(_ => (Guid.NewGuid(), 0));

        Assert.Equal([(Member, 20)], DownloadRotation.Shares([.. idle, (Member, 50)], batchSize: 20, round: 4));
        Assert.Equal(
            [(LibraryOwnerId, 1), (Member, 9)],
            DownloadRotation.Shares([(LibraryOwnerId, 1), (Member, 50)], batchSize: 10, round: 0));
        Assert.Empty(DownloadRotation.Shares([(LibraryOwnerId, 0), (Member, 0)], batchSize: 10, round: 0));
    }

    [Fact]
    public void Idle_accounts_between_busy_ones_do_not_decide_who_gets_the_odd_item()
    {
        var idle = Enumerable.Range(0, 18).Select(_ => (Guid.NewGuid(), 0));
        (Guid, int)[] owners = [(LibraryOwnerId, 50), .. idle, (Member, 50)];

        var firsts = Enumerable.Range(0, 20)
            .Select(round => DownloadRotation.Shares(owners, batchSize: 1, round).Single().OwnerId)
            .ToList();

        Assert.Equal(10, firsts.Count(o => o == LibraryOwnerId));
        Assert.Equal(10, firsts.Count(o => o == Member));
    }

    [PostgresFact]
    public async Task A_round_gives_the_whole_batch_to_the_one_account_with_requests_waiting()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted, batchSize: 4);
        await using (var db = database.NewContext())
        {
            db.Users.AddRange(
                DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic),
                DownloadOwnersTests.Account(TestUsers.SecondFriendId, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.AddRange(Enumerable.Range(1, 5).Select(i => YouTubeItem(Member, $"asked-{i}", "silence.opus")));
            await db.SaveChangesAsync();

            Assert.Equal(new DownloadRoundResult(4, 0, 4), await RunRoundAsync(db, options));
        }
    }

    [PostgresFact]
    public async Task Folder_storage_fetches_the_library_owners_requests_and_leaves_a_members_waiting()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Folders, batchSize: 2);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.AddRange(
                YouTubeItem(Member, "theirs", "silence.opus"),
                YouTubeItem(LibraryOwnerId, "mine-1", "silence.opus"),
                YouTubeItem(LibraryOwnerId, "mine-2", "silence.flac"));
            await db.SaveChangesAsync();
        }

        string? requestedDirectory = null;
        await using (var db = database.NewContext())
        {
            var round = await RunRoundAsync(db, options, onRequest: req => requestedDirectory = req.DestinationDirectory);
            Assert.Equal(new DownloadRoundResult(2, 2, 0), round);
            Assert.Equal(default, await RunRoundAsync(db, options, round: 1));
        }
        Assert.Equal(WishlistDownloadProcessor.StagingDirectory(options.Value), requestedDirectory);

        await using var check = database.NewContext();
        var theirs = await check.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.OwnerUserId == Member);
        Assert.Equal((WishlistItemStatus.Pending, 0), (theirs.Status, theirs.AttemptCount));
        Assert.Empty(await check.Songs.IgnoreQueryFilters().ToListAsync());
        Assert.Empty(await check.AudioAssets.ToListAsync());
    }

    [PostgresFact]
    public async Task A_revoke_saved_after_a_round_read_its_accounts_stops_that_accounts_claim()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.AddRange(
                YouTubeItem(LibraryOwnerId, "mine", "silence.opus"),
                YouTubeItem(Member, "theirs", "silence.opus"));
            await db.SaveChangesAsync();
        }

        var requested = new List<string>();
        await using (var db = database.NewContext())
        {
            var owners = await DownloadOwners.EligibleAsync(db, StorageMode.Hosted, default);
            Assert.Equal([LibraryOwnerId, Member], owners);

            await using (var admin = database.NewContext())
            {
                (await admin.Users.SingleAsync(u => u.Id == Member)).Capabilities = Capability.TrackListening;
                await admin.SaveChangesAsync();
            }

            var round = await Processor(options, onRequest: req => { lock (requested) requested.Add(req.Title); })
                .ProcessRoundAsync(db, owners, 0, default);
            Assert.Equal(new DownloadRoundResult(1, 1, 0), round);
        }

        Assert.Equal(["mine"], requested);
        await using var check = database.NewContext();
        var theirs = await check.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.OwnerUserId == Member);
        Assert.Equal((WishlistItemStatus.Pending, 0), (theirs.Status, theirs.AttemptCount));
    }

    [PostgresFact]
    public async Task A_member_past_their_daily_downloads_waits_while_the_library_owner_is_fetched()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted, batchSize: 6, configure: o => o.MemberMaxDownloadsPerDay = 2);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            var removedThisMorning = MemberSong("earlier", DateTime.UtcNow.AddHours(-2));
            removedThisMorning.SoftDelete();
            db.Songs.AddRange(removedThisMorning, MemberSong("yesterday", DateTime.UtcNow.AddHours(-30)));
            foreach (var owner in new[] { LibraryOwnerId, Member })
                db.WishlistItems.AddRange(
                    YouTubeItem(owner, "one", "silence.opus"),
                    YouTubeItem(owner, "two", "silence.opus"),
                    YouTubeItem(owner, "three", "silence.opus"));
            await db.SaveChangesAsync();
        }

        await using (var db = database.NewContext())
        {
            var processor = Processor(options);
            Assert.Equal((3, 1), (
                await processor.ClaimableCountAsync(db, LibraryOwnerId, default),
                await processor.ClaimableCountAsync(db, Member, default)));

            Assert.Equal(new DownloadRoundResult(4, 3, 1), await RunRoundAsync(db, options));
            Assert.Equal(0, await processor.ClaimableCountAsync(db, Member, default));
            Assert.Equal(default, await RunRoundAsync(db, options, round: 1));
        }

        await using var check = database.NewContext();
        var members = await check.WishlistItems.IgnoreQueryFilters().Where(w => w.OwnerUserId == Member).ToListAsync();
        Assert.Equal((2, 1), (
            members.Count(w => w.Status == WishlistItemStatus.Pending),
            members.Count(w => w.Status == WishlistItemStatus.Downloaded)));
    }

    [PostgresFact]
    public async Task A_member_who_removes_a_downloaded_request_gets_no_download_back_for_the_day()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted, configure: o => o.MemberMaxDownloadsPerDay = 1);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.Add(YouTubeItem(Member, "one", "silence.opus"));
            await db.SaveChangesAsync();
            Assert.Equal(new DownloadRoundResult(1, 0, 1), await RunRoundAsync(db, options));
        }

        await using (var db = database.NewContext())
        {
            db.WishlistItems.Remove(await db.WishlistItems.IgnoreQueryFilters().SingleAsync());
            db.WishlistItems.Add(YouTubeItem(Member, "two", "silence.flac"));
            await db.SaveChangesAsync();
        }

        await using (var db = database.NewContext())
        {
            Assert.Equal(0, await Processor(options).ClaimableCountAsync(db, Member, default));
            Assert.Equal(default, await RunRoundAsync(db, options));
        }
    }

    [PostgresFact]
    public async Task A_removed_song_downloaded_again_counts_as_one_of_the_days_downloads()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted, configure: o => o.MemberMaxDownloadsPerDay = 1);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.Add(YouTubeItem(Member, "again", "silence.opus", videoId: "one"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);

            var song = await db.Songs.IgnoreQueryFilters().SingleAsync();
            song.SoftDelete();
            song.IndexedAtUtc = DateTime.UtcNow.AddDays(-2);
            db.WishlistItems.Add(YouTubeItem(Member, "again", "silence.opus", videoId: "two"));
            await db.SaveChangesAsync();
        }

        await using (var db = database.NewContext())
        {
            Assert.Equal(new DownloadRoundResult(1, 0, 1), await RunRoundAsync(db, options));
            Assert.Null((await db.Songs.IgnoreQueryFilters().SingleAsync()).DeletedAtUtc);
            db.WishlistItems.Add(YouTubeItem(Member, "later", "silence.flac"));
            await db.SaveChangesAsync();
            Assert.Equal(0, await Processor(options).ClaimableCountAsync(db, Member, default));
        }
    }

    [PostgresFact]
    public async Task A_song_downloaded_again_onto_a_row_from_an_earlier_day_counts_as_one_of_the_days_downloads()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(StorageMode.Hosted, configure: o => o.MemberMaxDownloadsPerDay = 1);
        await using (var db = database.NewContext())
        {
            db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            db.WishlistItems.Add(YouTubeItem(Member, "again", "silence.opus", videoId: "one"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);

            (await db.Songs.IgnoreQueryFilters().SingleAsync()).IndexedAtUtc = DateTime.UtcNow.AddDays(-2);
            db.WishlistItems.Add(YouTubeItem(Member, "again", "silence.opus", videoId: "two"));
            await db.SaveChangesAsync();
        }

        await using (var db = database.NewContext())
        {
            Assert.Equal(new DownloadRoundResult(1, 0, 1), await RunRoundAsync(db, options));
            Assert.Equal(1, await db.Songs.IgnoreQueryFilters().CountAsync());
            db.WishlistItems.Add(YouTubeItem(Member, "later", "silence.flac"));
            await db.SaveChangesAsync();
            Assert.Equal(0, await Processor(options).ClaimableCountAsync(db, Member, default));
        }
    }

    // ── helpers ──────────────────────────────────────────────────────────

    /// <summary>One round of the worker: the accounts it would read, and the batch it would share between them.</summary>
    private async Task<DownloadRoundResult> RunRoundAsync(
        MusicHoarderDbContext db, IOptions<MusicEnricherOptions> options, long round = 0,
        FakeMusicVideoDownloader? videos = null, Action<DownloadRequest>? onRequest = null)
    {
        var owners = await DownloadOwners.EligibleAsync(db, options.Value.StorageMode, default);
        return await Processor(options, videos, onRequest).ProcessRoundAsync(db, owners, round, default);
    }

    /// <summary>The body of <c>GET /songs</c> for <paramref name="caller"/>, as the route serializes it.</summary>
    private async Task<string> SongsJsonAsync(PostgresTestDatabase database, CurrentUser caller)
    {
        await using var db = database.NewContextFor(caller);
        var result = await ListSongsCaller.Invoke(db, Downloads, caller: caller);
        return JsonSerializer.Serialize(((IValueHttpResult)result).Value, SongsEndpoints.SongsListJson);
    }

    private IOptions<MusicEnricherOptions> Options(
        StorageMode mode, int batchSize = 20, Action<MusicEnricherOptions>? configure = null)
    {
        var options = new MusicEnricherOptions
        {
            SourceDirectory = Source,
            DestinationDirectory = Destination,
            DownloadDirectory = Downloads,
            DownloadProvider = "fake",
            DownloadMusicVideos = true,
            WishlistDownloadBatchSize = batchSize,
            StorageMode = mode,
        };
        configure?.Invoke(options);
        return Microsoft.Extensions.Options.Options.Create(options);
    }

    /// <summary>Removes the one stored file and its songs, as removing the last song that plays it does.</summary>
    private static async Task<string> PurgeTheStoredFileAsync(MusicHoarderDbContext db)
    {
        var asset = await db.AudioAssets.SingleAsync();
        asset.PurgedAtUtc = DateTime.UtcNow;
        foreach (var song in await db.Songs.IgnoreQueryFilters().Where(s => s.SourcePath == asset.StoragePath).ToListAsync())
            song.SoftDelete();
        await db.SaveChangesAsync();
        File.Delete(asset.StoragePath);
        return asset.StoragePath;
    }

    private static AudioAssetRegistry Registry(IOptions<MusicEnricherOptions> options)
        => new(options, TimeProvider.System, NullLogger<AudioAssetRegistry>.Instance);

    private static WishlistDownloadProcessor Processor(
        IOptions<MusicEnricherOptions> options, FakeMusicVideoDownloader? videos = null, Action<DownloadRequest>? onRequest = null,
        DownloadedSongRows? rows = null)
        => new(
            [new FixtureProvider(onRequest)],
            new DownloadProgressTracker(),
            videos ?? new FakeMusicVideoDownloader(),
            new MusicVideoChannel(),
            new FakeDownloadArtworkEmbedder(),
            Registry(options),
            rows ?? TestDownloadedSongRows.Create(),
            options,
            NullLogger<WishlistDownloadProcessor>.Instance);

    /// <summary>The scan the worker and the auto-scan run over the download folder, reading real tags.</summary>
    internal static IndexService Index(MusicHoarderDbContext db, IOptions<MusicEnricherOptions> options, Func<Task>? whileScanning = null)
        => new(
            new HookedScanner(new FileScanner(new FileSystem(), new NoFpcalc(), NullLogger<FileScanner>.Instance), whileScanning),
            db,
            new ScanProgressTracker(),
            new TestOwnerLookupService(),
            new CoverArtResolver(new FileSystem(), new TagLibEmbeddedPictureReader(NullLogger<TagLibEmbeddedPictureReader>.Instance)),
            options,
            new MusicVideoChannel(),
            NullLogger<IndexService>.Instance);

    private static UpgradeMergeService UpgradeMerge(MusicHoarderDbContext db, IOptions<MusicEnricherOptions> options)
        => new(
            db, new JobManager(), new TestOwnerLookupService(), new MusicVideoChannel(),
            new LibraryDestinationCleaner(new FileSystem()),
            new StaticOptionsMonitor<SlskdOptions>(new SlskdOptions()), options, Registry(options),
            NullLogger<UpgradeMergeService>.Instance);

    internal static SongReportService ReportService(MusicHoarderDbContext db, IOptions<MusicEnricherOptions> options)
        => new(
            db, new FileSystem(), new LibraryDestinationCleaner(new FileSystem()), options,
            new StaticOptionsMonitor<SlskdOptions>(new SlskdOptions()), Registry(options),
            TestReplacedState.For(db), NullLogger<SongReportService>.Instance);

    private static HostedLibraryBuilder HostedBuilder(PostgresTestDatabase database, IOptions<MusicEnricherOptions> options)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => database.NewContext());
        return new HostedLibraryBuilder(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Registry(options),
            options,
            TestPipelineMetrics.Create(),
            NullLogger<HostedLibraryBuilder>.Instance);
    }

    /// <summary>One of the member's songs, first indexed at <paramref name="indexedAt"/>.</summary>
    private static SongMetadata MemberSong(string title, DateTime indexedAt) => new()
    {
        OwnerUserId = Member,
        SourcePath = $"/elsewhere/{title}.opus",
        FileName = $"{title}.opus",
        Extension = ".opus",
        FileSizeBytes = 1,
        LastModifiedUtc = indexedAt,
        IndexedAtUtc = indexedAt,
        Title = title,
    };

    /// <summary>
    /// A request for one YouTube video, as a playlist subscription adds it: no Spotify id, and a music
    /// video asked for. The album names the fixture the provider writes.
    /// </summary>
    private static WishlistItem YouTubeItem(
        Guid owner, string title, string fixture, WishlistItemOrigin origin = WishlistItemOrigin.UserRequested,
        string? videoId = null)
    {
        videoId ??= $"{owner.ToString("N")[..8]}-{title}";
        return new WishlistItem
        {
            OwnerUserId = owner,
            Origin = origin,
            YouTubeVideoId = videoId,
            SourceUrl = $"https://www.youtube.com/watch?v={videoId}",
            Title = title,
            Artist = "Requested Artist",
            Album = fixture,
            DurationMs = 1_000,
            DownloadMusicVideo = true,
            Status = WishlistItemStatus.Pending,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        };
    }

    /// <summary>Writes the fixture a request's album names into the folder the processor asks for.</summary>
    private sealed class FixtureProvider(Action<DownloadRequest>? onRequest) : IDownloadProvider
    {
        public string Name => "fake";

        public Task<DownloadResult> DownloadAsync(DownloadRequest req, CancellationToken ct)
        {
            onRequest?.Invoke(req);
            Directory.CreateDirectory(req.DestinationDirectory);
            var target = Path.Combine(req.DestinationDirectory, $"{Guid.NewGuid():N}{Path.GetExtension(req.Album)}");
            File.Copy(Path.Combine(FixtureDir, req.Album!), target);
            return Task.FromResult(DownloadResult.Ok(target));
        }
    }

    /// <summary>A tag reader that cannot open anything, as when a download is truncated or unreadable.</summary>
    /// <summary>Runs something else after the scan listed its files and before it saves them.</summary>
    private sealed class HookedScanner(IFileScanner scanner, Func<Task>? whileScanning) : IFileScanner
    {
        public async Task<SongMetadata?> ScanFileAsync(string filePath, bool tagsOnly = false, CancellationToken cancellationToken = default)
        {
            if (whileScanning is not null)
                await whileScanning();
            return await scanner.ScanFileAsync(filePath, tagsOnly, cancellationToken);
        }
    }

    private sealed class UnreadableScanner : IFileScanner
    {
        public Task<SongMetadata?> ScanFileAsync(string filePath, bool tagsOnly = false, CancellationToken ct = default) =>
            Task.FromResult<SongMetadata?>(null);
    }

    /// <summary>Completes <paramref name="read"/> once a query naming <paramref name="table"/> has run.</summary>
    private sealed class OnReading(string table, TaskCompletionSource read) : DbCommandInterceptor
    {
        public override ValueTask<System.Data.Common.DbDataReader> ReaderExecutedAsync(
            System.Data.Common.DbCommand command, CommandExecutedEventData eventData,
            System.Data.Common.DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains($"\"{table}\"", StringComparison.Ordinal))
                read.TrySetResult();
            return base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>Runs <paramref name="onSave"/> as the save that records a newly stored file begins.</summary>
    private sealed class OnStoringSave(Action onSave) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<AudioAsset>().Any(e => e.State is EntityState.Added or EntityState.Modified))
                onSave();
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>Deletes every file under <paramref name="root"/> once the save that records a stored file has committed.</summary>
    private sealed class LosesParkedFilesAfterStoring(string root) : SaveChangesInterceptor
    {
        private bool _storing;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _storing = eventData.Context!.ChangeTracker.Entries<AudioAsset>().Any(e => e.State == EntityState.Added);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (_storing)
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                    File.Delete(file);
            return base.SavedChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>Fails the save that records a newly stored file after it has committed.</summary>
    private sealed class LostCommitAcknowledgement : SaveChangesInterceptor
    {
        private bool _storing;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _storing = eventData.Context!.ChangeTracker.Entries<AudioAsset>().Any(e => e.State == EntityState.Added);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default) =>
            _storing ? throw new DbUpdateException("the commit was not acknowledged") : base.SavedChangesAsync(eventData, result, cancellationToken);
    }

    /// <summary>Fails every save after the one that records a newly stored file.</summary>
    private sealed class FailingSavesAfterStoring : SaveChangesInterceptor
    {
        private bool _stored;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_stored)
                throw new DbUpdateException("a later save failed");
            _stored = eventData.Context!.ChangeTracker.Entries<AudioAsset>().Any(e => e.State == EntityState.Added);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>Fails every save after the one that writes a new song row.</summary>
    private sealed class FailingSavesAfterSongCreation : SaveChangesInterceptor
    {
        private bool _created;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_created)
                throw new DbUpdateException("a later save failed");
            _created = eventData.Context!.ChangeTracker.Entries<SongMetadata>().Any(e => e.State == EntityState.Added);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class NoFpcalc : IFpcalcService
    {
        public Task<FpcalcOutcome> GetFingerprintAsync(string filePath, int? maxLengthSeconds = null, CancellationToken ct = default) =>
            Task.FromResult(FpcalcOutcome.Failure("tag-only scans never fingerprint"));
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
