using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Sharing;
using MusicHoarder.Api.Wishlist;
using static MusicHoarder.Api.Endpoints.PlaylistsEndpoints;

namespace MusicHoarder.Api.Tests.Playlists;

/// <summary>Importing a list an account already has: what it asks for, what it leaves, and what it makes.</summary>
public sealed class ListImportTests
{
    private static readonly Guid MemberId = TestUsers.FriendId;

    private static readonly CurrentUser Member =
        new(TestUsers.FriendId, "member@test.local", UserRole.Member, "Member", Capability.DownloadMusic);

    private static readonly CurrentUser OtherMember =
        new(TestUsers.SecondFriendId, "other@test.local", UserRole.Member, "Other", Capability.DownloadMusic);

    private static readonly CurrentUser CannotDownload =
        new(TestUsers.FriendId, "member@test.local", UserRole.Member, "Member", Capability.TrackListening);

    private const string TwoPlaylists = """
        Track name,Artist name,Playlist name
        Owned,Band,Road trip
        First,Band,Road trip
        Second,Band,Road trip
        Third,Band,Evening
        Owned,Band,Evening
        """;

    private readonly DbContextOptions<MusicHoarderDbContext> _options =
        new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    [Fact]
    public async Task A_preview_counts_what_the_import_would_do_and_writes_nothing()
    {
        await SeedSong(MemberId, 1, "Band", "Owned");
        await SeedItem(MemberId, "Band", "First");

        var preview = Value<PlaylistImportPreviewResponse>(await Preview(Member, "list.csv", TwoPlaylists, limit: 2));

        Assert.True(preview.CanRequest);
        Assert.Equal((1, 1, 1, 1), (preview.MatchedCount, preview.AlreadyRequestedCount, preview.RequestCount, preview.LeftOutCount));
        Assert.Equal([("Road trip", 3, 1), ("Evening", 2, 1)],
            preview.Playlists.Select(p => (p.Name, p.TrackCount, p.MatchedCount)));
        await using var db = Context(Member);
        Assert.Equal(1, await db.WishlistItems.CountAsync());
        Assert.Empty(await db.Playlists.ToListAsync());
        Assert.Empty(await db.WishlistSources.ToListAsync());
    }

    [Fact]
    public async Task The_quota_leaves_songs_out_and_importing_again_adds_them_without_repeating_anything()
    {
        await SeedSong(MemberId, 1, "Band", "Owned");

        var first = await Imported(Member, TwoPlaylists, limit: 2);

        Assert.Equal((2, 1, 1), (first.Requested, first.InLibrary, first.LeftOut));
        Assert.Equal([["Owned", "First", "Second"], ["Owned"]], await Tracklists(MemberId));

        // The two requests finish, which frees the quota.
        await using (var db = new MusicHoarderDbContext(_options))
        {
            foreach (var item in await db.WishlistItems.Where(w => w.Status == WishlistItemStatus.Pending).ToListAsync())
                item.Status = WishlistItemStatus.Downloaded;
            await db.SaveChangesAsync();
        }

        var second = await Imported(Member, TwoPlaylists, limit: 2);
        var third = await Imported(Member, TwoPlaylists, limit: 2);

        Assert.Equal((1, 2, 0), (second.Requested, second.AlreadyRequested, second.LeftOut));
        Assert.Equal((0, 3, 0), (third.Requested, third.AlreadyRequested, third.LeftOut));
        Assert.Equal(first.PlaylistIds, third.PlaylistIds);
        Assert.Equal([["Owned", "First", "Second"], ["Third", "Owned"]], await Tracklists(MemberId));
        await using var after = new MusicHoarderDbContext(_options);
        Assert.Equal(4, await after.WishlistItems.CountAsync());
        Assert.Equal(2, await after.WishlistSources.CountAsync());
        Assert.Equal(2, await after.Playlists.CountAsync());
    }

    [Fact]
    public async Task An_imported_playlist_fills_in_as_its_songs_arrive()
    {
        var imported = await Imported(Member, "Artist,Title\nBand,First\nBand,Second\n", name: "Mine");
        await SeedSong(MemberId, 7, "Band", "Second");
        await using (var db = new MusicHoarderDbContext(_options))
        {
            var item = await db.WishlistItems.SingleAsync(w => w.Title == "Second");
            item.Status = WishlistItemStatus.Downloaded;
            item.DownloadedSongId = 7;
            await db.SaveChangesAsync();
        }

        var playlist = await Playlist(Member, Assert.Single(imported.PlaylistIds));

        Assert.Equal("Mine", playlist.Name);
        Assert.Equal("imported", playlist.Source!.Type);
        Assert.Equal([7], playlist.SongIds);
        Assert.Equal(1, playlist.MissingCount);
    }

    [Fact]
    public async Task One_members_import_never_touches_or_reveals_another_members()
    {
        await SeedSong(MemberId, 1, "Band", "Owned");
        await Imported(Member, TwoPlaylists);

        var preview = Value<PlaylistImportPreviewResponse>(await Preview(OtherMember, "list.csv", TwoPlaylists));
        var other = await Imported(OtherMember, TwoPlaylists);

        Assert.Equal((0, 0, 4), (preview.MatchedCount, preview.AlreadyRequestedCount, preview.RequestCount));
        Assert.Equal((4, 0, 0), (other.Requested, other.InLibrary, other.AlreadyRequested));
        await using var db = new MusicHoarderDbContext(_options);
        Assert.Equal(3, await db.WishlistItems.CountAsync(w => w.OwnerUserId == MemberId && w.Status == WishlistItemStatus.Pending));
        Assert.Equal(4, await db.WishlistItems.CountAsync(w => w.OwnerUserId == TestUsers.SecondFriendId));
        Assert.Equal(2, await db.Playlists.CountAsync(p => p.OwnerUserId == TestUsers.SecondFriendId));
        Assert.Empty(await db.WishlistItems.Where(w => w.OwnerUserId == TestUsers.SecondFriendId && w.DownloadedSongId != null).ToListAsync());
    }

    [Fact]
    public async Task Without_the_download_capability_an_import_only_takes_what_the_library_has()
    {
        await SeedSong(MemberId, 1, "Band", "Owned");

        var preview = Value<PlaylistImportPreviewResponse>(await Preview(CannotDownload, "list.csv", TwoPlaylists));
        var refused = await Import(CannotDownload, "list.csv", TwoPlaylists, request: true);
        var imported = await Imported(CannotDownload, TwoPlaylists, request: false);
        var again = await Imported(CannotDownload, TwoPlaylists, request: false);

        Assert.False(preview.CanRequest);
        Assert.Equal((0, 0), (preview.RequestCount, preview.LeftOutCount));
        Assert.Equal(StatusCodes.Status403Forbidden, ((IStatusCodeHttpResult)refused).StatusCode);
        Assert.Equal(imported.PlaylistIds, again.PlaylistIds);
        await using var db = new MusicHoarderDbContext(_options);
        Assert.Empty(await db.WishlistItems.ToListAsync());
        Assert.Empty(await db.WishlistSources.ToListAsync());
        Assert.Equal([1, 1], (await db.PlaylistEntries.ToListAsync()).Select(e => e.SongId));
    }

    [Fact]
    public async Task A_member_on_a_shared_folder_server_may_not_request_by_import()
    {
        var preview = Value<PlaylistImportPreviewResponse>(
            await Preview(Member, "list.csv", TwoPlaylists, storage: StorageMode.Folders));
        var refused = await Import(Member, "list.csv", TwoPlaylists, request: true, storage: StorageMode.Folders);

        Assert.False(preview.CanRequest);
        var problem = Assert.IsType<ProblemHttpResult>(refused);
        Assert.Equal(StatusCodes.Status409Conflict, problem.StatusCode);
        Assert.Equal(MemberRequests.NeedsHostedStorage, problem.ProblemDetails.Extensions["errorCode"]);
        await using var db = new MusicHoarderDbContext(_options);
        Assert.Empty(await db.WishlistItems.ToListAsync());
    }

    [Fact]
    public async Task A_spotify_library_file_asks_for_songs_and_makes_no_playlist()
    {
        var json = """{ "tracks": [ { "artist": "Band", "track": "First" }, { "artist": "Band", "track": "First" } ] }""";

        var imported = Value<PlaylistImportResponse>(await Import(Member, "YourLibrary.json", json, request: true));

        Assert.Equal((1, 0), (imported.Requested, imported.PlaylistIds.Count));
        await using var db = new MusicHoarderDbContext(_options);
        var item = await db.WishlistItems.SingleAsync();
        Assert.Equal((WishlistItemStatus.Pending, WishlistItemOrigin.UserRequested, (int?)null),
            (item.Status, item.Origin, item.WishlistSourceId));
    }

    [Fact]
    public async Task A_deselected_song_is_left_out_along_with_its_repeats()
    {
        await SeedSong(MemberId, 1, "Band", "Owned");
        var csv = "Artist,Title\nBand,Owned\nBand,First\nBand,Owned\n";

        var imported = Value<PlaylistImportResponse>(
            await Import(Member, "list.csv", csv, request: true, excluded: "0"));

        Assert.Equal((1, 0), (imported.Requested, imported.InLibrary));
        Assert.Equal([["First"]], await Tracklists(MemberId));
    }

    [Fact]
    public async Task An_imported_playlist_can_be_renamed_and_deleted_and_is_found_again_by_its_first_name()
    {
        var first = await Imported(Member, "Artist,Title\nBand,First\n", name: "Mine");
        var id = Assert.Single(first.PlaylistIds);
        await using (var db = Context(Member))
        {
            var renamed = await PlaylistsEndpoints.UpdatePlaylist(
                id, new UpdatePlaylistRequest("Yours", null), db, Accessor(Member), TestLibraryScope.For(Member),
                new TestOwnerLookupService(), new NoExporter(), new LibraryPlaylistExportQueue(), default);
            Assert.Equal("Yours", Value<PlaylistDto>(renamed).Name);
        }

        var again = await Imported(Member, "Artist,Title\nBand,First\n", name: "Mine");

        Assert.Equal([id], again.PlaylistIds);
        await using var after = Context(Member);
        await PlaylistsEndpoints.DeletePlaylist(id, after, new NoExporter(), default);
        Assert.Empty(await after.Playlists.ToListAsync());
        Assert.Empty(await after.WishlistSources.ToListAsync());
        Assert.Equal(1, await after.WishlistItems.CountAsync());
    }

    [Fact]
    public async Task An_imported_list_does_not_use_up_the_playlist_source_quota_and_cannot_be_added_as_a_source()
    {
        await Imported(Member, TwoPlaylists);
        await using var db = Context(Member);

        var room = await MemberQuotas.SourcesAsync(
            db, new MusicEnricherOptions { MemberMaxWishlistSources = 1 }, new QuotaHolder(MemberId, Exempt: false), default);

        Assert.Equal(0, room.Used);
    }

    [Theory]
    [InlineData("list.txt", "Artist,Title\na,b\n")]
    [InlineData("list.csv", "a,b\nc,d\n")]
    [InlineData("list.json", "{}")]
    public async Task An_unreadable_upload_is_a_bad_request(string fileName, string content)
    {
        var preview = await Preview(Member, fileName, content);
        var import = await Import(Member, fileName, content, request: true);

        Assert.Equal(StatusCodes.Status400BadRequest, ((IStatusCodeHttpResult)preview).StatusCode);
        Assert.Equal(StatusCodes.Status400BadRequest, ((IStatusCodeHttpResult)import).StatusCode);
    }

    private sealed class NoExporter : ILibraryPlaylistExporter
    {
        public Task<LibraryPlaylistExportResult> RunAsync(CancellationToken ct = default) =>
            Task.FromResult(new LibraryPlaylistExportResult(0, 0, 0));

        public Task RemoveFileAsync(string? filePath, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static TestCurrentUserAccessor Accessor(CurrentUser user) => new(user);

    private MusicHoarderDbContext Context(CurrentUser user) => new(_options, new TestCurrentUserAccessor(user));

    private static IOptions<MusicEnricherOptions> Settings(StorageMode storage, int limit) =>
        Microsoft.Extensions.Options.Options.Create(
            new MusicEnricherOptions { StorageMode = storage, MemberMaxOutstandingRequests = limit });

    private async Task<IResult> Preview(
        CurrentUser user, string fileName, string content, int limit = 100, StorageMode storage = StorageMode.Hosted)
    {
        await using var db = Context(user);
        var options = Settings(storage, limit);
        return await PlaylistsEndpoints.PreviewImport(
            Upload(fileName, content), new M3uPlaylistParser(),
            new ListImporter(db, Accessor(user), TestLibraryScope.For(user), new M3uTrackMatcher(), options),
            Accessor(user), options, default);
    }

    private async Task<IResult> Import(
        CurrentUser user, string fileName, string content, bool request, string? name = null, int limit = 100,
        StorageMode storage = StorageMode.Hosted, string excluded = "")
    {
        await using var db = Context(user);
        var options = Settings(storage, limit);
        return await PlaylistsEndpoints.ImportPlaylist(
            Upload(fileName, content, ("request", request ? "true" : "false"), ("name", name ?? ""), ("excluded", excluded)),
            new M3uPlaylistParser(),
            new ListImporter(db, Accessor(user), TestLibraryScope.For(user), new M3uTrackMatcher(), options),
            Accessor(user), new TestOwnerLookupService(), options, new JobManager(), new LibraryPlaylistExportQueue(), default);
    }

    private async Task<PlaylistImportResponse> Imported(
        CurrentUser user, string csv, bool request = true, string? name = null, int limit = 100) =>
        Value<PlaylistImportResponse>(await Import(user, "list.csv", csv, request, name, limit));

    private static HttpRequest Upload(string fileName, string content, params (string Name, string Value)[] fields)
    {
        const string boundary = "----ImportTestBoundary";
        var body = new StringBuilder();
        foreach (var (name, value) in fields)
            body.Append($"--{boundary}\r\nContent-Disposition: form-data; name=\"{name}\"\r\n\r\n{value}\r\n");
        body.Append($"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{fileName}\"\r\n\r\n");
        body.Append(content).Append($"\r\n--{boundary}--\r\n");

        var http = new DefaultHttpContext();
        http.Request.Method = HttpMethods.Post;
        http.Request.ContentType = $"multipart/form-data; boundary={boundary}";
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body.ToString()));
        http.Request.ContentLength = http.Request.Body.Length;
        return http.Request;
    }

    private async Task<PlaylistDto> Playlist(CurrentUser user, int id)
    {
        await using var db = Context(user);
        return Value<PlaylistDto>(await PlaylistsEndpoints.GetPlaylist(id, db, TestLibraryScope.For(user), default));
    }

    // Each imported playlist's tracks by title, as recorded on its source.
    private async Task<List<List<string>>> Tracklists(Guid ownerId)
    {
        await using var db = new MusicHoarderDbContext(_options);
        var rows = await db.WishlistSourceTracks
            .Where(t => t.WishlistSource.OwnerUserId == ownerId)
            .OrderBy(t => t.WishlistSourceId).ThenBy(t => t.Position)
            .Select(t => new { t.WishlistSourceId, t.WishlistItem.Title })
            .ToListAsync();
        return rows.GroupBy(r => r.WishlistSourceId).Select(g => g.Select(r => r.Title).ToList()).ToList();
    }

    private static T Value<T>(IResult result) =>
        Assert.IsType<T>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);

    private async Task SeedSong(Guid ownerId, int id, string artist, string title)
    {
        await using var db = new MusicHoarderDbContext(_options);
        db.Songs.Add(new SongMetadata
        {
            Id = id,
            OwnerUserId = ownerId,
            SourcePath = $"/music/{id}.mp3",
            FileName = $"{title}.mp3",
            Extension = ".mp3",
            FileSizeBytes = 1,
            Artist = artist,
            AlbumArtist = artist,
            Title = title,
            LibraryBuildStatus = LibraryBuildStatus.Done,
            DestinationPath = $"/dest/{id}.mp3",
            LastModifiedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            IndexedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        });
        await db.SaveChangesAsync();
    }

    private async Task SeedItem(Guid ownerId, string artist, string title)
    {
        await using var db = new MusicHoarderDbContext(_options);
        db.WishlistItems.Add(new WishlistItem { OwnerUserId = ownerId, Artist = artist, Title = title });
        await db.SaveChangesAsync();
    }
}
