using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Deezer;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>
/// Which wishlist row an import takes over, what it writes on that row, and what it answers. The
/// Deezer-only cases are in <see cref="Catalog.ImportDeezerTrackTests"/>.
/// </summary>
public class ImportTrackRequeueTests
{
    private const string VideoId = "dQw4w9WgXcQ";
    private const string WatchUrl = "https://www.youtube.com/watch?v=dQw4w9WgXcQ";
    private const string SpotifyId = "4uLU6hMCjMI75M1A2tKUQC";
    private const string DeezerId = "3135556";
    private const string DeezerIsrc = "GBDUW0000059";
    private const string Cover = "https://i.scdn.co/image/new.jpg";

    private static readonly DateTime Earlier = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

    // ── which row ────────────────────────────────────────────────────────

    [Fact]
    public async Task A_video_link_takes_over_a_row_that_only_carries_the_url_and_gives_it_the_video_id()
    {
        await using var db = NewContext(Row("old", sourceUrl: WatchUrl));

        await Import(db, Body(sourceUrl: $"https://youtu.be/{VideoId}?t=10"));

        var only = await db.WishlistItems.SingleAsync();
        Assert.Equal(WishlistItemStatus.Pending, only.Status);
        Assert.Equal(VideoId, only.YouTubeVideoId);
    }

    [Fact]
    public async Task A_video_link_takes_over_the_row_a_playlist_sync_made_for_that_video_and_keeps_its_url()
    {
        const string syncedUrl = "https://music.youtube.com/watch?v=dQw4w9WgXcQ";
        await using var db = NewContext(Row("old", videoId: VideoId, sourceUrl: syncedUrl));

        await Import(db, Body(sourceUrl: WatchUrl));

        var only = await db.WishlistItems.SingleAsync();
        Assert.Equal(WishlistItemStatus.Pending, only.Status);
        Assert.Equal(syncedUrl, only.SourceUrl);
    }

    [Fact]
    public async Task A_row_taken_over_by_another_id_does_not_gain_the_video_id()
    {
        await using var db = NewContext(Row("old", spotifyId: SpotifyId));

        await Import(db, Body(spotifyId: SpotifyId, sourceUrl: WatchUrl));

        var only = await db.WishlistItems.SingleAsync();
        Assert.Equal(WishlistItemStatus.Pending, only.Status);
        Assert.Null(only.YouTubeVideoId);
        Assert.Null(only.SourceUrl);
    }

    [Theory]
    [InlineData(WishlistItemStatus.Downloaded)]
    [InlineData(WishlistItemStatus.SkippedOwned)]
    [InlineData(WishlistItemStatus.Downloading)]
    public async Task The_library_owner_naming_a_rows_own_id_requeues_it_whatever_its_status(WishlistItemStatus status)
    {
        await using var bySpotify = NewContext(Row("old", status, spotifyId: SpotifyId));
        await using var byUrl = NewContext(Row("old", status, sourceUrl: WatchUrl));
        await using var byVideo = NewContext(Row("old", status, videoId: VideoId));
        await using var byDeezer = NewContext(Row("old", status, deezerId: DeezerId, isrc: DeezerIsrc));

        await Import(bySpotify, Body(spotifyId: SpotifyId));
        await Import(byUrl, Body(sourceUrl: WatchUrl));
        await Import(byVideo, Body(sourceUrl: WatchUrl));
        await Import(byDeezer, Body(deezerId: DeezerId));

        foreach (var db in new[] { bySpotify, byUrl, byVideo, byDeezer })
            Assert.Equal(WishlistItemStatus.Pending, (await db.WishlistItems.SingleAsync()).Status);
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("url")]
    [InlineData("video")]
    public async Task A_row_naming_the_track_wins_over_an_older_row_that_shares_only_the_isrc(string key)
    {
        await using var db = NewContext(
            Row("isrc", isrc: DeezerIsrc),
            Row("named",
                spotifyId: key == "spotify" ? SpotifyId : null,
                sourceUrl: key == "url" ? WatchUrl : null,
                videoId: key == "video" ? VideoId : null));

        await Import(db, Body(spotifyId: SpotifyId, sourceUrl: WatchUrl, deezerId: DeezerId));

        Assert.Equal(["New", "isrc"], await Titles(db));
        Assert.Equal("New", (await db.WishlistItems.SingleAsync(w => w.DeezerTrackId == DeezerId)).Title);
    }

    [Fact]
    public async Task The_row_holding_the_deezer_id_wins_over_an_older_row_holding_the_spotify_id()
    {
        await using var db = NewContext(
            Row("spotify", spotifyId: SpotifyId),
            Row("deezer", deezerId: DeezerId));

        await Import(db, Body(spotifyId: SpotifyId, deezerId: DeezerId));

        Assert.Equal(["New", "spotify"], await Titles(db));
        Assert.Null((await db.WishlistItems.SingleAsync(w => w.SpotifyTrackId == SpotifyId)).DeezerTrackId);
    }

    [Fact]
    public async Task An_isrc_only_match_keeps_the_deezer_id_it_already_has()
    {
        await using var db = NewContext(Row("old", WishlistItemStatus.Downloaded, deezerId: "77", isrc: DeezerIsrc));

        await Import(db, Body(deezerId: DeezerId));

        Assert.Equal("77", (await db.WishlistItems.SingleAsync()).DeezerTrackId);
    }

    [Theory]
    [InlineData(WishlistItemStatus.Failed)]
    [InlineData(WishlistItemStatus.NotFound)]
    public async Task An_isrc_only_match_whose_download_came_to_nothing_is_requeued(WishlistItemStatus status)
    {
        await using var db = NewContext(Row("old", status, isrc: DeezerIsrc));

        await Import(db, Body(deezerId: DeezerId));

        var only = await db.WishlistItems.SingleAsync();
        Assert.Equal((WishlistItemStatus.Pending, "New", DeezerId), (only.Status, only.Title, only.DeezerTrackId));
    }

    [Fact]
    public async Task A_requeued_row_keeps_the_deezer_id_it_already_has()
    {
        await using var db = NewContext(Row("old", spotifyId: SpotifyId, deezerId: "77"));

        await Import(db, Body(spotifyId: SpotifyId, deezerId: DeezerId));

        var only = await db.WishlistItems.SingleAsync();
        Assert.Equal((WishlistItemStatus.Pending, "77"), (only.Status, only.DeezerTrackId));
    }

    [Fact]
    public async Task A_key_the_import_does_not_have_never_matches_a_row_that_lacks_it_too()
    {
        await using var db = NewContext(Row("bare"));

        await Import(db, Body(spotifyId: SpotifyId));
        await Import(db, Body(sourceUrl: WatchUrl));
        await Import(db, Body(deezerId: DeezerId), deezerIsrc: null);

        Assert.Equal(4, await db.WishlistItems.CountAsync());
        Assert.Equal(WishlistItemStatus.Failed, (await db.WishlistItems.SingleAsync(w => w.Title == "bare")).Status);
    }

    [Fact]
    public async Task Another_accounts_rows_and_the_demo_accounts_rows_are_never_matched()
    {
        await using var db = NewContext(
            Row("friend", owner: TestUsers.FriendId, sourceUrl: WatchUrl, videoId: VideoId, spotifyId: SpotifyId, deezerId: DeezerId, isrc: DeezerIsrc),
            Row("demo", owner: WellKnownUsers.DemoId, sourceUrl: WatchUrl, videoId: VideoId, spotifyId: SpotifyId, deezerId: DeezerId, isrc: DeezerIsrc));

        await Import(db, Body(spotifyId: SpotifyId, sourceUrl: WatchUrl, deezerId: DeezerId));

        await AssertOnlyANewOwnerRow(db);
    }

    [PostgresFact]
    public async Task The_match_runs_on_Postgres_and_only_within_the_account()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await using (var seed = pg.NewContext())
        {
            seed.WishlistItems.Add(
                Row("friend", owner: TestUsers.FriendId, sourceUrl: WatchUrl, videoId: VideoId, spotifyId: SpotifyId, deezerId: DeezerId, isrc: DeezerIsrc));
            await seed.SaveChangesAsync();
        }

        await using var db = pg.NewContextFor(TestCurrentUserAccessor.OwnerUser);
        await Import(db, Body(spotifyId: SpotifyId, sourceUrl: WatchUrl, deezerId: DeezerId));
        await AssertOnlyANewOwnerRow(db);

        foreach (var body in new[] { Body(spotifyId: SpotifyId), Body(sourceUrl: WatchUrl), Body(deezerId: DeezerId) })
        {
            await db.WishlistItems.ExecuteUpdateAsync(s => s.SetProperty(w => w.Status, WishlistItemStatus.Failed));
            db.ChangeTracker.Clear();
            await Import(db, body);
            Assert.Equal(WishlistItemStatus.Pending, (await db.WishlistItems.SingleAsync()).Status);
        }

        await db.WishlistItems.ExecuteUpdateAsync(s => s
            .SetProperty(w => w.Status, WishlistItemStatus.NotFound)
            .SetProperty(w => w.DeezerTrackId, (string?)null));
        db.ChangeTracker.Clear();
        await Import(db, Body(deezerId: DeezerId));
        var byIsrc = await db.WishlistItems.SingleAsync();
        Assert.Equal((WishlistItemStatus.Pending, DeezerId), (byIsrc.Status, byIsrc.DeezerTrackId));
    }

    // ── what is written ──────────────────────────────────────────────────

    [Fact]
    public async Task A_requeued_row_takes_what_the_import_says_and_keeps_where_it_came_from()
    {
        var row = Row("old", spotifyId: SpotifyId, isrc: "OLDISRC00001");
        row.Origin = WishlistItemOrigin.AlbumCompletion;
        row.WishlistSourceId = 7;
        row.AttemptCount = 3;
        row.LastError = "boom";
        await using var db = NewContext(row);

        await Import(db, Body(spotifyId: SpotifyId, isrc: "NEWISRC00001", durationMs: 5000, coverUrl: Cover, musicVideo: false));

        var item = await db.WishlistItems.SingleAsync();
        Assert.Equal(("New", "New Artist", "New Album", "NEWISRC00001", 5000, Cover, false),
            (item.Title, item.Artist, item.Album, item.Isrc, item.DurationMs, item.AlbumArt, item.DownloadMusicVideo));
        Assert.Equal((WishlistItemStatus.Pending, 0, null), (item.Status, item.AttemptCount, item.LastError));
        Assert.True(item.UpdatedAtUtc > Earlier);
        Assert.Equal((WishlistItemOrigin.AlbumCompletion, 7, Earlier, Earlier),
            (item.Origin, item.WishlistSourceId, item.CreatedAtUtc, item.SpotifyAddedAtUtc));
    }

    [Fact]
    public async Task A_requeued_row_keeps_what_the_import_leaves_blank()
    {
        await using var db = NewContext(Row("old", spotifyId: SpotifyId, isrc: "OLDISRC00001"));

        await Import(db, Body(spotifyId: SpotifyId));

        var item = await db.WishlistItems.SingleAsync();
        Assert.Equal(("OLDISRC00001", 1234, "https://i.scdn.co/image/old.jpg", true),
            (item.Isrc, item.DurationMs, item.AlbumArt, item.DownloadMusicVideo));
    }

    [Fact]
    public async Task A_new_row_carries_every_key_and_sorts_to_the_top()
    {
        await using var db = NewContext();
        var before = DateTime.UtcNow;

        await Import(db, Body(spotifyId: SpotifyId, sourceUrl: WatchUrl, deezerId: DeezerId, isrc: "TYPED0000001",
            durationMs: 5000, coverUrl: Cover, musicVideo: true));

        var item = await db.WishlistItems.SingleAsync();
        Assert.Equal((SpotifyId, WatchUrl, VideoId, DeezerId, "TYPED0000001"),
            (item.SpotifyTrackId, item.SourceUrl, item.YouTubeVideoId, item.DeezerTrackId, item.Isrc));
        Assert.Equal(("New", "New Artist", "New Album", 5000, Cover, true),
            (item.Title, item.Artist, item.Album, item.DurationMs, item.AlbumArt, item.DownloadMusicVideo));
        Assert.Equal((WellKnownUsers.OwnerId, null, WishlistItemStatus.Pending, WishlistItemOrigin.UserRequested),
            (item.OwnerUserId, item.WishlistSourceId, item.Status, item.Origin));
        Assert.InRange(item.CreatedAtUtc, before, DateTime.UtcNow);
        Assert.Equal((item.CreatedAtUtc, item.CreatedAtUtc), (item.UpdatedAtUtc, item.SpotifyAddedAtUtc));
    }

    // ── what is answered ─────────────────────────────────────────────────

    [Fact]
    public async Task The_answer_names_the_row_its_status_and_the_job()
    {
        await using var queued = NewContext();
        await using var leftAlone = NewContext(Row("old", WishlistItemStatus.Downloaded, isrc: DeezerIsrc));

        var accepted = await Import(queued, Body(spotifyId: SpotifyId));
        var untouched = await Import(leftAlone, Body(deezerId: DeezerId));

        var id = (await queued.WishlistItems.SingleAsync()).Id;
        Assert.Matches($$"""^\{"wishlistItemId":{{id}},"jobStarted":true,"jobId":"[0-9a-f-]{36}","status":"Pending"\}$""", Json(accepted));
        Assert.Equal(StatusCodes.Status202Accepted, ((IStatusCodeHttpResult)accepted).StatusCode);

        id = (await leftAlone.WishlistItems.SingleAsync()).Id;
        Assert.Equal($$"""{"wishlistItemId":{{id}},"jobStarted":false,"jobId":null,"status":"Downloaded"}""", Json(untouched));
        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)untouched).StatusCode);
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private static string Json(IResult result) =>
        JsonSerializer.Serialize(((IValueHttpResult)result).Value, JsonSerializerOptions.Web);

    private static async Task<List<string>> Titles(MusicHoarderDbContext db) =>
        [.. (await db.WishlistItems.Select(w => w.Title).ToListAsync()).Order(StringComparer.Ordinal)];

    private static async Task AssertOnlyANewOwnerRow(MusicHoarderDbContext db)
    {
        var mine = await db.WishlistItems.SingleAsync();
        Assert.Equal((WellKnownUsers.OwnerId, "New"), (mine.OwnerUserId, mine.Title));
        var others = await db.WishlistItems.IgnoreQueryFilters().AsNoTracking()
            .Where(w => w.OwnerUserId != WellKnownUsers.OwnerId).ToListAsync();
        Assert.NotEmpty(others);
        Assert.All(others, w =>
        {
            Assert.Equal((WishlistItemStatus.Failed, Earlier), (w.Status, w.UpdatedAtUtc));
            Assert.NotEqual("New", w.Title);
        });
    }

    /// <summary>A context scoped to the library owner, as a request's is, over these rows.</summary>
    private static MusicHoarderDbContext NewContext(params WishlistItem[] rows)
    {
        var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options,
            new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser));
        foreach (var row in rows)
        {
            db.WishlistItems.Add(row);
            db.SaveChanges();
        }
        db.ChangeTracker.Clear();
        return db;
    }

    private static WishlistItem Row(
        string title, WishlistItemStatus status = WishlistItemStatus.Failed, Guid? owner = null, string? sourceUrl = null,
        string? videoId = null, string? spotifyId = null, string? deezerId = null, string? isrc = null) => new()
        {
            OwnerUserId = owner ?? WellKnownUsers.OwnerId,
            Title = title,
            Artist = "Old Artist",
            Album = "Old Album",
            SourceUrl = sourceUrl,
            YouTubeVideoId = videoId,
            SpotifyTrackId = spotifyId,
            DeezerTrackId = deezerId,
            Isrc = isrc,
            DurationMs = 1234,
            AlbumArt = "https://i.scdn.co/image/old.jpg",
            DownloadMusicVideo = true,
            Status = status,
            SpotifyAddedAtUtc = Earlier,
            CreatedAtUtc = Earlier,
            UpdatedAtUtc = Earlier,
        };

    private static ImportTrackRequest Body(
        string? spotifyId = null, string? sourceUrl = null, string? deezerId = null, string? isrc = null,
        int? durationMs = null, string? coverUrl = null, bool? musicVideo = null) =>
        new(Source: null, Title: "New", Artist: "New Artist", Album: "New Album", DurationMs: durationMs, CoverUrl: coverUrl,
            SpotifyTrackId: spotifyId, Isrc: isrc, SourceUrl: sourceUrl, DownloadMusicVideo: musicVideo, DeezerTrackId: deezerId);

    private static Task<IResult> Import(MusicHoarderDbContext db, ImportTrackRequest body, string? deezerIsrc = DeezerIsrc)
    {
        var deezer = new FakeDeezerCatalogService();
        deezer.TracksById[DeezerId] = new DeezerCatalogTrack(
            DeezerId, "Harder, Better, Faster, Stronger", "Daft Punk", "Discovery", 2001, 4, 224_000, deezerIsrc);
        return ImportEndpoints.ImportTrack(
            body, db, new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser), new JobManager(), deezer,
            new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions { EnableWishlistDownloads = true, DownloadDirectory = "/downloads" }),
            default);
    }
}
