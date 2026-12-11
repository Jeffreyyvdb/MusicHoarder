using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Artists;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Discover;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Import;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Artists;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Deezer;
using MusicHoarder.Api.Tests.Discover;
using MusicHoarder.Api.Tests.Import;
using MusicHoarder.Api.Tests.Endpoints;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Tests.Wishlist;

/// <summary>
/// What a member who may download gets from the request routes that the library owner does not: no
/// reach into the library owner's Spotify account, job controls or instance-wide catalog links, no
/// music videos, and answers without the host's paths or its tools' error text.
/// </summary>
public sealed class MemberRequestTests
{
    private const string HostPath = "/srv/music/downloads/.staging/a.opus";
    private const string RawError = "yt-dlp exited 1: ERROR: unable to open /srv/music/cookies.txt";
    private const string ServerHint = "YouTube is asking this server to sign in. Upload fresh cookies in Settings.";
    private const string SpotifyPlaylistId = "37i9dQZF1DXcBWIGoYBM5M";
    private const string VideoUrl = "https://www.youtube.com/watch?v=dQw4w9WgXcQ";

    private static readonly ResolvePlaylistRequest SpotifyLink = new($"https://open.spotify.com/playlist/{SpotifyPlaylistId}");

    private static readonly Guid Member = TestUsers.FriendId;

    private static readonly CurrentUser MemberUser =
        new(Member, "member@test.local", UserRole.Member, "Member", Capability.DownloadMusic | Capability.TrackListening);

    private static readonly CurrentUser LibraryOwnerUser = TestCurrentUserAccessor.OwnerUser;

    // ── sources ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("LikedSongs", null)]
    [InlineData("Playlist", SpotifyPlaylistId)]
    public async Task A_member_is_refused_a_source_read_through_the_library_owners_spotify(string type, string? playlistId)
    {
        await using var db = NewContext(MemberUser);

        var outcome = await RouteHarness.SendAsync(
            MemberUser, "POST", "/api/wishlist/sources", Hosted(db), Source(type, playlistId));

        Assert.Equal(StatusCodes.Status409Conflict, outcome.Status);
        Assert.Equal(MemberRequests.SpotifySourceUnavailable, outcome.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(outcome.Text("detail")));
        Assert.Empty(await db.WishlistSources.IgnoreQueryFilters().ToListAsync());
    }

    [Theory]
    [InlineData("SpotifyArchivePlaylist")]
    [InlineData("DeezerPlaylist")]
    [InlineData("YouTubePlaylist")]
    public async Task A_member_may_subscribe_to_a_source_that_needs_no_spotify_account(string type)
    {
        await using var db = NewContext(MemberUser);

        var outcome = await RouteHarness.SendAsync(
            MemberUser, "POST", "/api/wishlist/sources", Hosted(db), Source(type, SpotifyPlaylistId));

        AssertReachedTheWishlistService(outcome);
    }

    [Fact]
    public async Task The_library_owner_still_adds_their_spotify_likes()
    {
        await using var db = NewContext(LibraryOwnerUser);

        var outcome = await RouteHarness.SendAsync(
            LibraryOwnerUser, "POST", "/api/wishlist/sources", Hosted(db), Source("LikedSongs", null));

        AssertReachedTheWishlistService(outcome);
    }

    [Theory]
    [InlineData(WishlistItemStatus.Pending, StatusCodes.Status200OK)]
    [InlineData(WishlistItemStatus.Downloading, StatusCodes.Status409Conflict)]
    public async Task A_member_can_remove_a_waiting_request_but_not_one_held_by_the_worker(
        WishlistItemStatus status, int expected)
    {
        await using var db = NewContext(MemberUser);
        var item = Item(Member, "request", status);
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        var outcome = await RouteHarness.SendAsync(MemberUser, "DELETE", $"/api/wishlist/items/{item.Id}", Hosted(db));

        Assert.Equal(expected, outcome.Status);
        Assert.Equal(status == WishlistItemStatus.Downloading, await db.WishlistItems.AnyAsync(w => w.Id == item.Id));
    }

    // ── what a member is told ────────────────────────────────────────────

    [Fact]
    public async Task A_members_wishlist_names_no_host_path_and_no_provider_error()
    {
        await using var db = NewContext(MemberUser);
        db.WishlistItems.AddRange(
            Item(Member, "done", WishlistItemStatus.Downloaded, path: HostPath),
            Item(Member, "failed", WishlistItemStatus.Failed, error: RawError),
            Item(Member, "missing", WishlistItemStatus.NotFound, error: RawError),
            Item(Member, "waiting", WishlistItemStatus.Pending));
        await db.SaveChangesAsync();

        var outcome = await RouteHarness.SendAsync(MemberUser, "GET", "/api/wishlist", Hosted(db));

        Assert.Equal(StatusCodes.Status200OK, outcome.Status);
        var rows = Rows(outcome);
        Assert.All(rows.Values, row => Assert.Equal(JsonValueKind.Null, row.GetProperty("downloadedFilePath").ValueKind));
        Assert.Equal(MemberRequests.DownloadFailed, rows["failed"].GetProperty("lastError").GetString());
        Assert.Equal(MemberRequests.NothingFound, rows["missing"].GetProperty("lastError").GetString());
        Assert.Equal(JsonValueKind.Null, rows["waiting"].GetProperty("lastError").ValueKind);
        Assert.DoesNotContain("/srv/", outcome.Body!.Value.GetRawText());
        Assert.DoesNotContain("yt-dlp", outcome.Body!.Value.GetRawText());
    }

    [Fact]
    public async Task An_admins_wishlist_keeps_the_path_and_the_providers_own_words()
    {
        await using var db = NewContext(LibraryOwnerUser);
        db.WishlistItems.AddRange(
            Item(WellKnownUsers.OwnerId, "done", WishlistItemStatus.Downloaded, path: HostPath),
            Item(WellKnownUsers.OwnerId, "failed", WishlistItemStatus.Failed, error: RawError));
        await db.SaveChangesAsync();

        var rows = Rows(await RouteHarness.SendAsync(LibraryOwnerUser, "GET", "/api/wishlist", Hosted(db)));

        Assert.Equal(HostPath, rows["done"].GetProperty("downloadedFilePath").GetString());
        Assert.Equal(RawError, rows["failed"].GetProperty("lastError").GetString());
    }

    [Fact]
    public async Task A_video_that_cannot_be_read_tells_a_member_nothing_about_the_server()
    {
        var youTube = new UnreadableYouTube();

        var member = await RouteHarness.SendAsync(
            MemberUser, "POST", "/api/import/resolve", Hosted(youTube: youTube), new ImportResolveRequest(VideoUrl));
        var admin = await RouteHarness.SendAsync(
            LibraryOwnerUser, "POST", "/api/import/resolve", Hosted(youTube: youTube), new ImportResolveRequest(VideoUrl));

        Assert.Equal((StatusCodes.Status422UnprocessableEntity, "youtube_probe_failed"), (member.Status, member.Error));
        Assert.NotEqual(ServerHint, member.Text("message"));
        Assert.False(string.IsNullOrWhiteSpace(member.Text("message")));
        Assert.Null(member.Text("detail"));
        Assert.Equal((ServerHint, RawError), (admin.Text("message"), admin.Text("detail")));
    }

    [Fact]
    public async Task A_playlist_that_cannot_be_read_tells_a_member_nothing_about_the_server()
    {
        var youTube = new UnreadableYouTube();
        await using var db = NewContext(MemberUser);
        var link = new ResolvePlaylistRequest("https://www.youtube.com/playlist?list=PLrAXtmErZgOeiKm4sgNOknGvNjby9efdf");

        var member = await RouteHarness.SendAsync(MemberUser, "POST", "/api/discover/resolve", Hosted(db, youTube), link);
        var admin = await RouteHarness.SendAsync(LibraryOwnerUser, "POST", "/api/discover/resolve", Hosted(db, youTube), link);

        Assert.Equal((StatusCodes.Status422UnprocessableEntity, "youtube_playlist_unreadable"), (member.Status, member.Error));
        Assert.NotEqual(ServerHint, member.Text("message"));
        Assert.Null(member.Text("detail"));
        Assert.Equal((ServerHint, RawError), (admin.Text("message"), admin.Text("detail")));
    }

    [Theory]
    [InlineData("https://www.youtube.com/playlist?list=LL")]
    [InlineData("https://www.youtube.com/playlist?list=WL")]
    [InlineData("https://music.youtube.com/playlist?list=LM")]
    public async Task A_member_is_refused_a_youtube_list_that_belongs_to_an_account(string url)
    {
        var youTube = new UnreadableYouTube();
        await using var db = NewContext(MemberUser);
        var link = new ResolvePlaylistRequest(url);

        var member = await RouteHarness.SendAsync(MemberUser, "POST", "/api/discover/resolve", Hosted(db, youTube), link);
        var admin = await RouteHarness.SendAsync(LibraryOwnerUser, "POST", "/api/discover/resolve", Hosted(db, youTube), link);

        Assert.Equal((StatusCodes.Status400BadRequest, MemberRequests.YouTubeListUnavailable), (member.Status, member.ErrorCode));
        Assert.Equal(0, youTube.Reads(Member));
        Assert.Equal((StatusCodes.Status422UnprocessableEntity, "youtube_playlist_unreadable"), (admin.Status, admin.Error));
    }

    [Theory]
    [InlineData("LL")]
    [InlineData("WL")]
    [InlineData("LM")]
    [InlineData("PL?list=LL&x")]
    public async Task A_member_cannot_subscribe_to_a_youtube_list_that_belongs_to_an_account(string listId)
    {
        await using var db = NewContext(MemberUser);

        var outcome = await RouteHarness.SendAsync(
            MemberUser, "POST", "/api/wishlist/sources", Hosted(db), Source("YouTubePlaylist", listId));

        Assert.Equal((StatusCodes.Status400BadRequest, MemberRequests.YouTubeListUnavailable), (outcome.Status, outcome.ErrorCode));
        Assert.Empty(await db.WishlistSources.IgnoreQueryFilters().ToListAsync());
    }

    // ── the library owner's Spotify account ──────────────────────────────

    [Fact]
    public async Task A_members_spotify_playlist_link_is_answered_from_the_archive_without_asking_spotify()
    {
        await using var db = NewContext(MemberUser);
        var spotify = new CountingSpotify();
        var archive = new FakeSpotifyPlaylistArchive().With(
            FakeSpotifyPlaylistArchive.Playlist(SpotifyPlaylistId), FakeSpotifyPlaylistArchive.Track("0aaaaaaaaaaaaaaaaaaaa1", "One"));

        var outcome = await RouteHarness.SendAsync(
            MemberUser, "POST", "/api/discover/resolve", Hosted(db, spotify: spotify, archive: archive),
            SpotifyLink);

        Assert.Equal(StatusCodes.Status200OK, outcome.Status);
        Assert.Equal(DiscoverEndpoints.ArchiveProvider, outcome.Text("provider"));
        Assert.Equal(0, spotify.Lookups);
    }

    [Fact]
    public async Task A_members_spotify_playlist_link_the_archive_lacks_is_refused_without_asking_spotify()
    {
        await using var db = NewContext(MemberUser);
        var spotify = new CountingSpotify();

        var outcome = await RouteHarness.SendAsync(
            MemberUser, "POST", "/api/discover/resolve", Hosted(db, spotify: spotify, archive: new FakeSpotifyPlaylistArchive()),
            SpotifyLink);

        Assert.Equal((StatusCodes.Status422UnprocessableEntity, "spotify_not_archived"), (outcome.Status, outcome.Error));
        Assert.Equal(0, spotify.Lookups);
    }

    [Fact]
    public async Task The_library_owners_spotify_playlist_link_still_asks_spotify_first()
    {
        await using var db = NewContext(LibraryOwnerUser);
        var spotify = new CountingSpotify();

        var outcome = await RouteHarness.SendAsync(
            LibraryOwnerUser, "POST", "/api/discover/resolve", Hosted(db, spotify: spotify, archive: new FakeSpotifyPlaylistArchive()),
            SpotifyLink);

        Assert.Equal(1, spotify.Lookups);
        Assert.Equal("spotify", outcome.Text("provider"));
    }

    // ── music videos ─────────────────────────────────────────────────────

    [Fact]
    public async Task A_members_import_never_asks_for_the_music_video_and_the_library_owners_keeps_its_choice()
    {
        await using var members = ArtistTestKit.NewContext();
        await using var libraryOwners = ArtistTestKit.NewContext();

        await Import(members, MemberUser, new JobManager(), downloadMusicVideo: true);
        await Import(libraryOwners, LibraryOwnerUser, new JobManager(), downloadMusicVideo: true);

        Assert.False((await members.WishlistItems.SingleAsync()).DownloadMusicVideo);
        Assert.True((await libraryOwners.WishlistItems.SingleAsync()).DownloadMusicVideo);
    }

    // ── artwork ──────────────────────────────────────────────────────────

    [Fact]
    public async Task A_members_import_keeps_the_videos_own_thumbnail_and_never_the_cover_it_named()
    {
        await using var members = ArtistTestKit.NewContext();
        await using var libraryOwners = ArtistTestKit.NewContext();
        const string internalUrl = "http://169.254.169.254/latest/meta-data/";
        const string cdnUrl = "https://i.scdn.co/image/ab67616d0000b273";

        await Import(members, MemberUser, new JobManager(), coverUrl: internalUrl);
        var rejected = await Import(libraryOwners, LibraryOwnerUser, new JobManager(), coverUrl: internalUrl);

        Assert.Equal("https://i.ytimg.com/vi/dQw4w9WgXcQ/hqdefault.jpg", (await members.WishlistItems.SingleAsync()).AlbumArt);
        Assert.Equal(StatusCodes.Status400BadRequest, ((IStatusCodeHttpResult)rejected).StatusCode);
        Assert.Empty(await libraryOwners.WishlistItems.ToListAsync());

        var accepted = await Import(libraryOwners, LibraryOwnerUser, new JobManager(), coverUrl: cdnUrl);
        Assert.Equal(StatusCodes.Status202Accepted, ((IStatusCodeHttpResult)accepted).StatusCode);
        Assert.Equal(cdnUrl, (await libraryOwners.WishlistItems.SingleAsync()).AlbumArt);
    }

    [Theory]
    [InlineData("4uLU6hMCjMI75M1A2tKUQC/../../me")]
    [InlineData("4uLU6hMCjMI75M1A2tKUQC?market=XX")]
    [InlineData("short")]
    public async Task A_member_is_refused_a_spotify_track_id_that_is_not_one(string spotifyTrackId)
    {
        await using var db = ArtistTestKit.NewContext();

        var result = await Import(db, MemberUser, new JobManager(), spotifyTrackId: spotifyTrackId);

        var problem = Assert.IsType<ProblemHttpResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, problem.StatusCode);
        Assert.Equal(MemberRequests.InvalidSpotifyTrackId, problem.ProblemDetails.Extensions["errorCode"]);
        Assert.Empty(await db.WishlistItems.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task A_member_may_import_a_real_spotify_track_id_and_the_library_owner_is_not_checked()
    {
        await using var members = ArtistTestKit.NewContext();
        await using var libraryOwners = ArtistTestKit.NewContext();

        await Import(members, MemberUser, new JobManager(), spotifyTrackId: "4uLU6hMCjMI75M1A2tKUQC");
        await Import(libraryOwners, LibraryOwnerUser, new JobManager(), spotifyTrackId: "not/an-id");

        Assert.Equal("4uLU6hMCjMI75M1A2tKUQC", (await members.WishlistItems.SingleAsync()).SpotifyTrackId);
        Assert.Equal("not/an-id", (await libraryOwners.WishlistItems.SingleAsync()).SpotifyTrackId);
    }

    // ── waking the download worker ───────────────────────────────────────

    [Fact]
    public async Task A_members_import_wakes_the_worker_and_leaves_a_paused_download_step_paused()
    {
        await using var db = ArtistTestKit.NewContext();
        var jobs = PausedDownloads();

        var result = await Import(db, MemberUser, jobs);

        Assert.Equal(StatusCodes.Status202Accepted, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.False(Value(result).GetProperty("jobStarted").GetBoolean());
        AssertOnlyWoken(jobs);
    }

    [Fact]
    public async Task The_library_owners_import_starts_the_download_job_as_it_always_has()
    {
        await using var db = ArtistTestKit.NewContext();
        var jobs = PausedDownloads();

        var result = await Import(db, LibraryOwnerUser, jobs);

        Assert.True(Value(result).GetProperty("jobStarted").GetBoolean());
        Assert.False(jobs.IsStepPaused(JobType.Download));
        Assert.True(jobs.DownloadTriggers.TryRead(out _));
        Assert.False(jobs.DownloadWakes.TryRead(out _));
    }

    [Fact]
    public async Task A_members_get_album_wakes_the_worker_and_leaves_a_paused_download_step_paused()
    {
        await using var db = ArtistTestKit.NewContext();
        var deezer = new FakeDeezerCatalogService();
        deezer.Albums["d"] = ArtistTestKit.Album("d", "Discovery", "Daft Punk", "One", "Two");
        var options = ArtistTestKit.EnricherOptions();
        var jobs = PausedDownloads();

        var result = await ArtistDiscographyEndpoints.Acquire(
            new ArtistDiscographyEndpoints.AcquireRequest("Daft Punk", [new("d", ["d"], "album")]),
            ArtistTestKit.Queuer(db, deezer, options), db, new TestCurrentUserAccessor(MemberUser), jobs,
            Microsoft.Extensions.Options.Options.Create(options), default);

        Assert.Equal(2, Value(result).GetProperty("queued").GetInt32());
        Assert.False(Value(result).GetProperty("jobStarted").GetBoolean());
        AssertOnlyWoken(jobs);
    }

    [Fact]
    public async Task A_members_retry_wakes_the_worker_and_the_library_owners_waits_for_the_next_sweep()
    {
        await using var db = ArtistTestKit.NewContext();
        var mine = Item(Member, "mine", WishlistItemStatus.Failed);
        var theirs = Item(WellKnownUsers.OwnerId, "theirs", WishlistItemStatus.Failed);
        db.WishlistItems.AddRange(mine, theirs);
        await db.SaveChangesAsync();
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions());

        var memberJobs = PausedDownloads();
        await WishlistEndpoints.RetryItem(mine.Id, db, new TestCurrentUserAccessor(MemberUser), memberJobs, options, default);
        var ownerJobs = PausedDownloads();
        await WishlistEndpoints.RetryItem(theirs.Id, db, new TestCurrentUserAccessor(LibraryOwnerUser), ownerJobs, options, default);

        AssertOnlyWoken(memberJobs);
        Assert.True(ownerJobs.IsStepPaused(JobType.Download));
        Assert.False(ownerJobs.DownloadTriggers.TryRead(out _));
        Assert.False(ownerJobs.DownloadWakes.TryRead(out _));
    }

    // ── instance-wide catalog links ──────────────────────────────────────

    [Fact]
    public async Task A_members_artist_page_stores_no_catalog_link_and_shows_the_candidates_unconfirmed()
    {
        await using var db = ArtistTestKit.NewContext();
        var song = ArtistTestKit.Song("Digital Love", "Discovery");
        song.OwnerUserId = Member;
        db.Songs.Add(song);
        await db.SaveChangesAsync();
        // The member owns what would prove the candidate: the link is still not theirs to settle.
        var deezer = DaftPunkCatalog();

        var page = await Discography(db, deezer, MemberUser).BuildAsync("Daft Punk", default);

        Assert.Equal("unconfirmed", page.Catalog.Status);
        Assert.Null(page.Catalog.DeezerArtistId);
        Assert.Equal(["real"], page.Candidates.Select(c => c.Id));
        Assert.Empty(page.Releases);
        Assert.Empty(await db.ArtistCatalogLinks.ToListAsync());
    }

    [Fact]
    public async Task A_members_artist_page_never_shows_the_link_the_library_owners_songs_proved()
    {
        await using var db = ArtistTestKit.NewContext();
        db.ArtistCatalogLinks.Add(TrustedDaftPunkLink());
        await db.SaveChangesAsync();

        var page = await Discography(db, DaftPunkCatalog(), MemberUser).BuildAsync("Daft Punk", default);

        Assert.Equal(("unconfirmed", null), (page.Catalog.Status, page.Catalog.DeezerArtistId));
        Assert.Equal(["real"], page.Candidates.Select(c => c.Id));
        Assert.Empty(page.Releases);
    }

    [Fact]
    public async Task A_members_artist_page_lists_the_discography_of_the_catalog_artist_they_follow()
    {
        await using var db = ArtistTestKit.NewContext();
        db.ArtistCatalogLinks.Add(TrustedDaftPunkLink());
        db.FollowedArtists.Add(new FollowedArtist
        {
            OwnerUserId = Member, DeezerArtistId = "real", Name = "Daft Punk", ArtistKey = "daft punk",
            FollowedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var page = await Discography(db, DaftPunkCatalog(), MemberUser).BuildAsync("Daft Punk", default);

        Assert.Equal(("followed", "real"), (page.Catalog.Status, page.Catalog.DeezerArtistId));
        Assert.Equal(["Discovery"], page.Releases.Select(r => r.Title));
    }

    [Fact]
    public async Task A_members_artist_page_counts_no_tracks_from_the_library_owners_canonical_albums()
    {
        await using var db = ArtistTestKit.NewContext();
        db.CanonicalAlbums.Add(new CanonicalAlbum
        {
            ArtistKey = "daft punk", AlbumKey = "discovery", DisplayArtist = "Daft Punk", DisplayTitle = "Discovery",
            Status = CanonicalAlbumStatus.Fetched, ResolvedTrackCount = 14,
        });
        db.FollowedArtists.Add(new FollowedArtist
        {
            OwnerUserId = Member, DeezerArtistId = "real", Name = "Daft Punk", ArtistKey = "daft punk",
            FollowedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var member = await Discography(db, DaftPunkCatalog(), MemberUser).BuildAsync("Daft Punk", default);
        var owner = await Discography(db, DaftPunkCatalog(), LibraryOwnerUser).BuildAsync("Daft Punk", default);

        Assert.Null(Assert.Single(member.Releases).TotalTracks);
        Assert.Equal(14, Assert.Single(owner.Releases).TotalTracks);
    }

    [Fact]
    public async Task A_members_artist_page_counts_their_own_queued_wishlist_tracks()
    {
        await using var db = NewContext(MemberUser);
        db.FollowedArtists.Add(new FollowedArtist
        {
            OwnerUserId = Member, DeezerArtistId = "real", Name = "Daft Punk", ArtistKey = "daft punk",
            FollowedAtUtc = DateTime.UtcNow,
        });
        db.WishlistItems.AddRange(
            new WishlistItem
            {
                OwnerUserId = Member, Origin = WishlistItemOrigin.ArtistRequest,
                Artist = "Daft Punk", Album = "Discovery", Title = "One More Time",
                Status = WishlistItemStatus.Pending, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
            },
            new WishlistItem
            {
                OwnerUserId = Member, Origin = WishlistItemOrigin.ArtistRequest,
                Artist = "Daft Punk", Album = "Discovery", Title = "Aerodynamic",
                Status = WishlistItemStatus.Failed, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
            });
        await db.SaveChangesAsync();

        var page = await Discography(db, DaftPunkCatalog(), MemberUser).BuildAsync("Daft Punk", default);
        var release = Assert.Single(page.Releases);
        Assert.Equal(1, release.QueuedTracks);
        Assert.Equal(1, release.FailedTracks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_member_cannot_import_a_direct_youtube_video_that_fails_an_anonymous_probe(bool binaryMissing)
    {
        await using var db = NewContext(MemberUser);
        var result = await ImportEndpoints.ImportTrack(
            new ImportTrackRequest(null, "Private Track", "Artist", null, null, null, null, null, VideoUrl, null),
            db, new TestCurrentUserAccessor(MemberUser), new JobManager(), new FakeDeezerCatalogService(),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                StorageMode = StorageMode.Hosted,
                EnableWishlistDownloads = true,
                DownloadDirectory = "/downloads",
            }),
            default,
            youTubeProbe: new UnreadableYouTube(binaryMissing));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.Empty(await db.WishlistItems.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task The_library_owners_artist_page_still_reads_the_stored_link()
    {
        await using var db = ArtistTestKit.NewContext();
        db.ArtistCatalogLinks.Add(TrustedDaftPunkLink());
        await db.SaveChangesAsync();

        var page = await Discography(db, DaftPunkCatalog(), LibraryOwnerUser).BuildAsync("Daft Punk", default);

        Assert.Equal(("linked", "real"), (page.Catalog.Status, page.Catalog.DeezerArtistId));
        Assert.Equal(["Discovery"], page.Releases.Select(r => r.Title));
    }

    private static ArtistCatalogLink TrustedDaftPunkLink() => new()
    {
        ArtistKey = "daft punk", Status = ArtistCatalogLinkStatus.Linked, DeezerArtistId = "real", Name = "Daft Punk",
    };

    [Fact]
    public async Task The_library_owners_artist_page_still_proves_and_stores_the_link()
    {
        await using var db = ArtistTestKit.NewContext();
        db.Songs.Add(ArtistTestKit.Song("Digital Love", "Discovery"));
        await db.SaveChangesAsync();

        var page = await Discography(db, DaftPunkCatalog(), LibraryOwnerUser).BuildAsync("Daft Punk", default);

        Assert.Equal("linked", page.Catalog.Status);
        Assert.Equal(ArtistCatalogLinkStatus.Linked, (await db.ArtistCatalogLinks.SingleAsync()).Status);
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private static MusicHoarderDbContext NewContext(CurrentUser caller) =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options,
            new TestCurrentUserAccessor(caller));

    private static Action<IServiceCollection> Hosted(
        MusicHoarderDbContext? db = null, UnreadableYouTube? youTube = null, ISpotifyApiService? spotify = null,
        ISpotifyPlaylistArchive? archive = null) => services =>
        {
            services.Configure<MusicEnricherOptions>(o => o.StorageMode = StorageMode.Hosted);
            services.AddSingleton<IProviderRegistry>(new StaticProviderRegistry()
                .Register(ProviderModuleIds.IntegrationDiscoverArchive, ProviderCategory.Integrations, supportsOrdering: false));
            if (db is not null) services.AddSingleton(db);
            if (youTube is not null)
            {
                services.AddSingleton<IYouTubeMetadataResolver>(youTube);
                services.AddSingleton<IYouTubePlaylistReader>(youTube);
            }
            if (spotify is not null) services.AddSingleton(spotify);
            if (archive is not null) services.AddSingleton(archive);
        };

    /// <summary>A subscription as each client sends it: the id under the name its provider's field has.</summary>
    private static AddWishlistSourceRequest Source(string type, string? playlistId) =>
        new(type, SourceType: null, PlaylistId: playlistId, DeezerPlaylistId: playlistId, AutoSync: true, YouTubePlaylistId: playlistId);

    /// <summary>
    /// The wishlist service is inert here, and the route reports its complaint as it does a provider's:
    /// a request that got that far was not refused.
    /// </summary>
    private static void AssertReachedTheWishlistService(RouteOutcome outcome)
    {
        Assert.Null(outcome.ErrorCode);
        Assert.Contains("Inert service", outcome.Text("message"));
    }

    private static Dictionary<string, JsonElement> Rows(RouteOutcome outcome) =>
        outcome.Body!.Value.GetProperty("items").EnumerateArray().ToDictionary(row => row.GetProperty("title").GetString()!);

    private static JsonElement Value(IResult result) =>
        JsonSerializer.SerializeToElement(((IValueHttpResult)result).Value, JsonSerializerOptions.Web);

    private static JobManager PausedDownloads()
    {
        var jobs = new JobManager();
        jobs.PauseStep(JobType.Download);
        return jobs;
    }

    /// <summary>The worker was told to look, and nothing a pause holds back was started or resumed.</summary>
    private static void AssertOnlyWoken(JobManager jobs)
    {
        Assert.True(jobs.DownloadWakes.TryRead(out _));
        Assert.True(jobs.IsStepPaused(JobType.Download));
        Assert.False(jobs.DownloadTriggers.TryRead(out _));
        Assert.NotEqual("Running", jobs.GetStepSnapshot(JobType.Download).Status);
    }

    private static Task<IResult> Import(
        MusicHoarderDbContext db, CurrentUser caller, JobManager jobs, bool? downloadMusicVideo = null,
        string? coverUrl = null, string? spotifyTrackId = null) =>
        ImportEndpoints.ImportTrack(
            new ImportTrackRequest(Source: null, Title: "Around the World", Artist: "Daft Punk", Album: "Homework",
                DurationMs: 200_000, CoverUrl: coverUrl, SpotifyTrackId: spotifyTrackId, Isrc: null,
                SourceUrl: spotifyTrackId is null ? VideoUrl : null, DownloadMusicVideo: downloadMusicVideo),
            db, new TestCurrentUserAccessor(caller), jobs, new FakeDeezerCatalogService(),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { EnableWishlistDownloads = true, DownloadDirectory = "/downloads" }),
            default, youTubeProbe: new FakeYouTubeMetadataResolver
            {
                Videos = { [VideoUrl] = new("Around the World", "Daft Punk", "Homework", 200_000, null) },
            });

    private static FakeDeezerCatalogService DaftPunkCatalog()
    {
        var deezer = new FakeDeezerCatalogService();
        deezer.ArtistSearchResults.Add(new DeezerArtistCandidate("Daft Punk", "p", "real"));
        deezer.ArtistReleases["real"] = [ArtistTestKit.Release("d", "Discovery")];
        return deezer;
    }

    private static ArtistDiscographyService Discography(MusicHoarderDbContext db, FakeDeezerCatalogService deezer, CurrentUser caller)
    {
        var options = Microsoft.Extensions.Options.Options.Create(ArtistTestKit.EnricherOptions());
        return new ArtistDiscographyService(
            db, deezer, new ArtistCatalogResolver(db, deezer, options, NullLogger<ArtistCatalogResolver>.Instance),
            new TestCurrentUserAccessor(caller), options);
    }

    private static WishlistItem Item(
        Guid owner, string title, WishlistItemStatus status, string? path = null, string? error = null) => new()
        {
            OwnerUserId = owner,
            Title = title,
            Artist = "Daft Punk",
            Status = status,
            DownloadedFilePath = path,
            LastError = error,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        };

    /// <summary>yt-dlp failing the way it does behind a datacenter bot check: a hint about the server, and its raw output.</summary>
    private sealed class UnreadableYouTube(bool binaryMissing = false) : IYouTubeMetadataResolver, IYouTubePlaylistReader
    {
        private readonly List<Guid> readers = [];

        public int Reads(Guid requestedBy) => readers.Count(r => r == requestedBy);

        public Task<YouTubeProbeOutcome> ProbeAsync(string url, Guid requestedBy, CancellationToken ct = default) =>
            Task.FromResult(binaryMissing ? YouTubeProbeOutcome.Missing() : YouTubeProbeOutcome.Failed(ServerHint, RawError));

        public Task<YouTubePlaylistOutcome> ReadAsync(string playlistId, int? maxEntries, Guid requestedBy, CancellationToken ct)
        {
            readers.Add(requestedBy);
            return Task.FromResult(YouTubePlaylistOutcome.Failed(ServerHint, RawError));
        }
    }

    private sealed class CountingSpotify : ISpotifyApiService
    {
        public int Lookups { get; private set; }

        public Task<SpotifyPlaylistLookupResult> GetPlaylistAsync(string playlistId, CancellationToken ct = default)
        {
            Lookups++;
            return Task.FromResult(new SpotifyPlaylistLookupResult(
                true, new SpotifyPlaylistItem(playlistId, "Mine", null, null, 3, null), false, null));
        }

        public Task<ISpotifyLibraryWriter> BindLibraryAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyLikedSongsResponse> GetLikedSongsAsync(int offset = 0, int limit = 50, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyPlaylistsResponse> GetPlaylistsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyPlaylistTracksResponse> GetPlaylistTracksAsync(string playlistId, int offset = 0, int limit = 50, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
