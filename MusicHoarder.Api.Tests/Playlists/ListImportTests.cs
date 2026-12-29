using System.Data.Common;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;
using MusicHoarder.Api.Tests.Endpoints;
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

    private DbContextOptions<MusicHoarderDbContext> _options =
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
        Assert.Equal((2, 1, 0), (first.PlaylistIds.Count, second.PlaylistIds.Count, third.PlaylistIds.Count));
        Assert.Equal((2, 0, 0), (first.CreatedPlaylists, second.CreatedPlaylists, third.CreatedPlaylists));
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
        Assert.Equal(4, imported.PlaylistIds.Concat(again.PlaylistIds).Distinct().Count());
        await using var db = new MusicHoarderDbContext(_options);
        Assert.Empty(await db.WishlistItems.ToListAsync());
        Assert.Empty(await db.WishlistSources.ToListAsync());
        Assert.Equal([1, 1, 1, 1], (await db.PlaylistEntries.ToListAsync()).Select(e => e.SongId));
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
                new TestOwnerLookupService(), new PlaylistsEndpointsTests.RecordingExporter(), new LibraryPlaylistExportQueue(), default);
            Assert.Equal("Yours", Value<PlaylistDto>(renamed).Name);
        }

        var again = await Imported(Member, "Artist,Title\nBand,First\nBand,Second\n", name: "Mine");

        Assert.Equal([id], again.PlaylistIds);
        await using var after = Context(Member);
        await PlaylistsEndpoints.DeletePlaylist(id, after, new PlaylistsEndpointsTests.RecordingExporter(), new PlaylistsEndpointsTests.RecordingCoverStore(), default, Accessor(Member));
        Assert.Empty(await after.Playlists.ToListAsync());
        Assert.Empty(await after.WishlistSources.ToListAsync());
        Assert.Equal(2, await after.WishlistItems.CountAsync());
    }

    [Fact]
    public async Task An_imported_list_does_not_use_up_the_playlist_source_quota()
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
    [InlineData("list.json", """{ "tracks": [ { "artist": "Band", "track": "\ud800" } ] }""")]
    public async Task An_unreadable_upload_is_a_bad_request(string fileName, string content)
    {
        var preview = await Preview(Member, fileName, content);
        var import = await Import(Member, fileName, content, request: true);

        Assert.Equal(StatusCodes.Status400BadRequest, ((IStatusCodeHttpResult)preview).StatusCode);
        Assert.Equal(StatusCodes.Status400BadRequest, ((IStatusCodeHttpResult)import).StatusCode);
    }

    private const string IdA = "4uLU6hMCjMI75M1A2tKUQC";
    private const string IdB = "0DiWol3AO6WpXZgp0goxAV";

    [Theory]
    [InlineData("Spotify id", IdA, IdB)]
    [InlineData("ISRC", "GBDUW0000059", "USRC17607839")]
    public async Task Two_recordings_of_one_name_stay_two_and_a_row_without_an_identifier_joins_the_first(
        string column, string first, string second)
    {
        var csv = $"Artist,Title,{column}\nBand,Song,\nBand,Song,{first}\nBand,Song,{second}\nBand,Song,{second}\n";

        var imported = await Imported(Member, csv);
        var again = await Imported(Member, csv);

        Assert.Equal((2, 0), (imported.Requested, imported.AlreadyRequested));
        Assert.Equal((0, 2), (again.Requested, again.AlreadyRequested));
        Assert.Equal([["Song", "Song"]], await Tracklists(MemberId));
    }

    [Fact]
    public async Task A_request_for_another_recording_of_the_name_does_not_stand_for_this_one()
    {
        await SeedItem(MemberId, "Band", "Song", i => i.SpotifyTrackId = IdA);

        var other = await Imported(Member, $"Artist,Title,Spotify id\nBand,Song,{IdB}\n");
        var unnamed = await Imported(Member, "Artist,Title\nBand,Song\n");

        Assert.Equal((1, 0), (other.Requested, other.AlreadyRequested));
        Assert.Equal((0, 1), (unnamed.Requested, unnamed.AlreadyRequested));
    }

    [Fact]
    public async Task An_import_without_requests_leaves_a_playlist_of_the_same_name_alone()
    {
        await SeedSong(MemberId, 1, "Band", "Owned");
        await SeedSong(MemberId, 2, "Band", "Other");

        var first = await Imported(Member, "Artist,Title\nBand,Owned\n", request: false, name: "Mine");
        var second = await Imported(Member, "Artist,Title\nBand,Other\n", request: false, name: "Mine");

        Assert.Equal((1, 1), (first.CreatedPlaylists, second.CreatedPlaylists));
        Assert.Equal([1], (await Playlist(Member, Assert.Single(first.PlaylistIds))).SongIds);
        Assert.Equal([2], (await Playlist(Member, Assert.Single(second.PlaylistIds))).SongIds);
    }

    [Fact]
    public async Task A_list_the_quota_leaves_out_whole_is_made_when_the_file_is_imported_again()
    {
        const string csv = "Artist,Title,Playlist\nBand,First,One\nBand,Second,Two\n";

        var first = await Imported(Member, csv, limit: 1);

        Assert.Equal((1, 1), (first.PlaylistIds.Count, first.LeftOut));
        await using (var db = new MusicHoarderDbContext(_options))
        {
            Assert.Equal("One", (await db.WishlistSources.SingleAsync()).Name);
            Assert.Equal("One", (await db.Playlists.SingleAsync()).Name);
        }

        var second = await Imported(Member, csv, limit: 2);

        Assert.Equal("Two", (await Playlist(Member, Assert.Single(second.PlaylistIds))).Name);
    }

    [Fact]
    public async Task A_playlist_line_that_names_only_its_file_takes_its_names_from_the_song()
    {
        await SeedSong(MemberId, 1, "Band", "Owned");
        const string m3u = "#EXTM3U\n/old/Owned.mp3\n";

        await Import(Member, "mix.m3u8", m3u, request: true);
        await Import(Member, "mix.m3u8", m3u, request: true);

        await using var db = new MusicHoarderDbContext(_options);
        var item = await db.WishlistItems.SingleAsync();
        Assert.Equal(("Band", "Owned", WishlistItemStatus.SkippedOwned, 1),
            (item.Artist, item.Title, item.Status, item.DownloadedSongId));
    }

    [Fact]
    public async Task Two_songs_of_one_name_that_an_M3U_names_by_file_are_both_kept()
    {
        await SeedSong(MemberId, 1, "Band", "Song");
        await SeedSong(MemberId, 2, "Band", "Song", "Song (2).mp3");
        await SeedItem(MemberId, "Band", "Song");
        const string m3u = "#EXTM3U\n#EXTINF:1,Band - Song\n/old/Song.mp3\n#EXTINF:1,Band - Song\n/old/Song (2).mp3\n";

        foreach (var request in new[] { true, false })
        {
            var imported = Value<PlaylistImportResponse>(await Import(Member, "mix.m3u8", m3u, request));
            var playlist = await Playlist(Member, Assert.Single(imported.PlaylistIds));
            Assert.Equal([1, 2], playlist.SongIds);
            Assert.Equal(0, playlist.MissingCount);
        }
    }

    [Theory]
    [InlineData(WishlistItemStatus.Pending, WishlistItemStatus.SkippedOwned, 1, 0)]
    [InlineData(WishlistItemStatus.NotFound, WishlistItemStatus.SkippedOwned, 1, 0)]
    [InlineData(WishlistItemStatus.Downloading, WishlistItemStatus.Downloading, null, 1)]
    public async Task An_old_request_for_a_song_the_library_has_is_settled_unless_it_is_downloading(
        WishlistItemStatus before, WishlistItemStatus after, int? songId, int missing)
    {
        await SeedSong(MemberId, 1, "Band", "Owned");
        await SeedItem(MemberId, "Band", "Owned", i => i.Status = before);

        var imported = await Imported(Member, "Artist,Title\nBand,Owned\n");

        var playlist = await Playlist(Member, Assert.Single(imported.PlaylistIds));
        Assert.Equal((songId is null ? 0 : 1, missing), (playlist.SongIds.Count, playlist.MissingCount));
        Assert.Empty(playlist.AddedSongIds);
        await using var db = new MusicHoarderDbContext(_options);
        var item = await db.WishlistItems.SingleAsync();
        Assert.Equal((after, songId), (item.Status, item.DownloadedSongId));
    }

    [Fact]
    public async Task A_song_can_be_taken_off_an_imported_playlist_and_only_off_that_one()
    {
        await SeedSong(MemberId, 1, "Band", "Owned");
        var imported = await Imported(Member, TwoPlaylists);
        var (roadTrip, evening) = (imported.PlaylistIds[0], imported.PlaylistIds[1]);

        var stranger = await RemoveSong(OtherMember, roadTrip, 1);
        var removed = Value<PlaylistDto>(await RemoveSong(Member, roadTrip, 1));
        var again = await RemoveSong(Member, roadTrip, 1);

        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)stranger).StatusCode);
        Assert.Equal((0, 2), (removed.SongIds.Count, removed.MissingCount));
        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)again).StatusCode);
        Assert.Equal([1], (await Playlist(Member, evening)).SongIds);
        await using var db = new MusicHoarderDbContext(_options);
        Assert.Equal(4, await db.WishlistItems.CountAsync());
    }

    [PostgresFact]
    public async Task An_import_that_fails_halfway_saves_nothing()
    {
        await using var database = await UsePostgresAsync();
        await SeedSong(MemberId, 1, "Band", "Owned");
        await SeedItem(MemberId, "Band", "Owned");

        var failed = await Import(Member, "list.csv", TwoPlaylists, request: true, interceptors: new FailsOnSourceTracks());

        Assert.Equal(StatusCodes.Status409Conflict, ((IStatusCodeHttpResult)failed).StatusCode);
        await using (var db = new MusicHoarderDbContext(_options))
        {
            Assert.Equal(WishlistItemStatus.Pending, (await db.WishlistItems.SingleAsync()).Status);
            Assert.Empty(await db.WishlistSources.ToListAsync());
            Assert.Empty(await db.Playlists.ToListAsync());
        }

        var retried = await Imported(Member, TwoPlaylists);
        Assert.Equal((3, 2), (retried.Requested, retried.PlaylistIds.Count));
    }

    [PostgresFact]
    public async Task Two_imports_of_one_file_at_once_add_it_once()
    {
        await using var database = await UsePostgresAsync();

        var both = await Task.WhenAll(Imported(Member, TwoPlaylists), Imported(Member, TwoPlaylists));

        Assert.Equal([0, 4], both.Select(r => r.Requested).Order());
        await using var db = new MusicHoarderDbContext(_options);
        Assert.Equal(4, await db.WishlistItems.CountAsync());
        Assert.Equal(2, await db.WishlistSources.CountAsync());
        Assert.Equal(2, await db.Playlists.CountAsync());
        Assert.Equal(5, await db.WishlistSourceTracks.CountAsync());
    }

    [PostgresFact]
    public async Task A_connection_lost_right_after_the_commit_imports_nothing_twice()
    {
        await using var database = await UsePostgresAsync();
        await SeedSong(MemberId, 1, "Band", "Owned");

        var asked = Value<PlaylistImportResponse>(await Import(
            Member, "list.csv", TwoPlaylists, request: true, limit: 2, interceptors: new LosesTheFirstCommitReply()));
        await Import(Member, "list.csv", TwoPlaylists, request: false, interceptors: new LosesTheFirstCommitReply());

        Assert.Equal((2, 1), (asked.Requested, asked.LeftOut));
        await using var db = new MusicHoarderDbContext(_options);
        Assert.Equal(2, await db.WishlistItems.CountAsync(w => w.Status == WishlistItemStatus.Pending));
        Assert.Equal(2, await db.Playlists.CountAsync(p => p.WishlistSourceId == null));
    }

    [Fact]
    public async Task A_request_keeps_the_identifier_a_repeat_in_the_file_gave_it()
    {
        const string header = "Track name,Artist name,Spotify - id\n";
        await Imported(Member, header + $"Song,Band,\nSong,Band,{new string('A', 22)}\n");

        var other = await Imported(Member, header + $"Song,Band,{new string('B', 22)}\n");

        Assert.Equal((1, 0), (other.Requested, other.AlreadyRequested));
    }

    [Fact]
    public async Task An_import_that_only_settles_an_old_request_names_the_playlist_it_filled()
    {
        const string csv = "Artist,Title\nBand,Later\n";
        var first = await Imported(Member, csv);
        await SeedSong(MemberId, 1, "Band", "Later");

        var second = await Imported(Member, csv);

        Assert.Equal(first.PlaylistIds, second.PlaylistIds);
        Assert.Equal([1], (await Playlist(Member, first.PlaylistIds[0])).SongIds);
    }

    [Fact]
    public async Task Taking_a_song_off_waits_for_an_import_of_the_same_account()
    {
        await SeedSong(MemberId, 1, "Band", "Owned");
        var playlist = (await Imported(Member, TwoPlaylists)).PlaylistIds[0];

        Task<IResult> removal;
        using (await ListImporter.LockAsync(MemberId, default))
        {
            removal = RemoveSong(Member, playlist, 1);
            await Task.Delay(100);
            Assert.False(removal.IsCompleted);
        }

        Assert.Empty(Value<PlaylistDto>(await removal).SongIds);
    }

    [Fact]
    public async Task The_library_owners_import_waits_while_their_worker_claims_requests()
    {
        Task<PlaylistImportResponse> import;
        using (await WishlistDownloadProcessor.LockClaimsAsync(TestUsers.OwnerId, default))
        {
            import = Task.Run(() => Imported(TestCurrentUserAccessor.OwnerUser, TwoPlaylists));
            await Task.Delay(100);
            Assert.False(import.IsCompleted);
        }

        Assert.Equal(4, (await import).Requested);
    }

    [PostgresFact]
    public async Task Importing_many_playlists_uses_a_constant_number_of_queries_and_at_most_two_saves()
    {
        await using var database = await UsePostgresAsync();
        await using (var seed = database.NewContext())
        {
            seed.Users.Add(DownloadOwnersTests.Account(TestUsers.SecondFriendId, UserRole.Member, Capability.DownloadMusic));
            await seed.SaveChangesAsync();
        }

        static string BuildCsv(int playlistCount, int tracksPerPlaylist)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Track name,Artist name,Playlist name");
            for (var p = 0; p < playlistCount; p++)
            {
                for (var t = 0; t < tracksPerPlaylist; t++)
                    sb.AppendLine($"Track {p}-{t},Artist {p},Playlist {p:D3}");
            }
            return sb.ToString();
        }

        async Task<(PlaylistImportResponse Response, SqlCaptureInterceptor Sql, SaveChangesCounter Saves)> RunAsync(
            CurrentUser user, string csv)
        {
            var sql = new SqlCaptureInterceptor();
            var saves = new SaveChangesCounter();
            var result = await Import(user, "list.csv", csv, request: true, limit: 1_000, interceptors: [sql, saves]);
            return (Value<PlaylistImportResponse>(result), sql, saves);
        }

        static int SelectCount(SqlCaptureInterceptor sql) =>
            sql.Captured.Count(q => q.Sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));

        var smallInitial = await RunAsync(OtherMember, BuildCsv(playlistCount: 5, tracksPerPlaylist: 2));
        var largeInitial = await RunAsync(Member, BuildCsv(playlistCount: 50, tracksPerPlaylist: 2));

        Assert.Equal(50, largeInitial.Response.CreatedPlaylists);
        Assert.Equal(50, largeInitial.Response.PlaylistIds.Count);
        Assert.Equal(100, largeInitial.Response.Requested);
        Assert.Equal(SelectCount(smallInitial.Sql), SelectCount(largeInitial.Sql));
        Assert.InRange(largeInitial.Saves.Count, 1, 2);
        Assert.Equal(1, largeInitial.Sql.Captured.Count(q => SqlCapture.IsSelectFrom(q.Sql, "WishlistSources")));
        Assert.Equal(0, largeInitial.Sql.Captured.Count(q => SqlCapture.IsSelectFrom(q.Sql, "Playlists")));
        Assert.Equal(0, largeInitial.Sql.Captured.Count(q => SqlCapture.IsSelectFrom(q.Sql, "WishlistSourceTracks")));

        // Re-import with one new track appended to every playlist.
        var smallUpdated = await RunAsync(OtherMember, BuildCsv(playlistCount: 5, tracksPerPlaylist: 3));
        var largeUpdated = await RunAsync(Member, BuildCsv(playlistCount: 50, tracksPerPlaylist: 3));

        Assert.Equal(0, largeUpdated.Response.CreatedPlaylists);
        Assert.Equal(50, largeUpdated.Response.PlaylistIds.Count);
        Assert.Equal(50, largeUpdated.Response.Requested);
        Assert.Equal(100, largeUpdated.Response.AlreadyRequested);
        Assert.Equal(SelectCount(smallUpdated.Sql), SelectCount(largeUpdated.Sql));
        Assert.InRange(largeUpdated.Saves.Count, 1, 2);
        Assert.Equal(1, largeUpdated.Sql.Captured.Count(q => SqlCapture.IsSelectFrom(q.Sql, "WishlistSources")));
        Assert.Equal(1, largeUpdated.Sql.Captured.Count(q => SqlCapture.IsSelectFrom(q.Sql, "Playlists")));
        Assert.Equal(1, largeUpdated.Sql.Captured.Count(q => SqlCapture.IsSelectFrom(q.Sql, "WishlistSourceTracks")));

        // Re-import unchanged: constant queries, no changes reported, at most 2 saves.
        var smallUnchanged = await RunAsync(OtherMember, BuildCsv(playlistCount: 5, tracksPerPlaylist: 3));
        var largeUnchanged = await RunAsync(Member, BuildCsv(playlistCount: 50, tracksPerPlaylist: 3));

        Assert.Empty(largeUnchanged.Response.PlaylistIds);
        Assert.Equal(0, largeUnchanged.Response.Requested);
        Assert.Equal(150, largeUnchanged.Response.AlreadyRequested);
        Assert.Equal(SelectCount(smallUnchanged.Sql), SelectCount(largeUnchanged.Sql));
        Assert.InRange(largeUnchanged.Saves.Count, 0, 2);

        await using var db = new MusicHoarderDbContext(_options);
        Assert.Equal(50, await db.WishlistSources.CountAsync(s => s.OwnerUserId == MemberId));
        Assert.Equal(50, await db.Playlists.CountAsync(p => p.OwnerUserId == MemberId));
        Assert.Equal(150, await db.WishlistItems.CountAsync(w => w.OwnerUserId == MemberId));
        Assert.Equal(150, await db.WishlistSourceTracks.CountAsync(t => t.WishlistSource.OwnerUserId == MemberId));
    }

    private sealed class SaveChangesCounter : SaveChangesInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class LosesTheFirstCommitReply : DbTransactionInterceptor
    {
        private bool _lost;

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (_lost) return Task.CompletedTask;
            _lost = true;
            throw new TimeoutException("The reply to the commit was lost.");
        }
    }

    private sealed class FailsOnSourceTracks : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            eventData.Context!.ChangeTracker.Entries<WishlistSourceTrack>().Any()
                ? throw new DbUpdateException("The save failed.")
                : ValueTask.FromResult(result);
    }

    /// <summary>Moves this test onto Postgres, with the retrying strategy the app runs with.</summary>
    private async Task<PostgresTestDatabase> UsePostgresAsync()
    {
        var database = await PostgresTestDatabase.CreateAsync();
        await using var seed = database.NewContext();
        _options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseNpgsql(seed.Database.GetConnectionString(), npgsql => npgsql.EnableRetryOnFailure())
            .Options;
        seed.Users.Add(DownloadOwnersTests.Account(MemberId, UserRole.Member, Capability.DownloadMusic));
        await seed.SaveChangesAsync();
        return database;
    }

    private async Task<IResult> RemoveSong(CurrentUser user, int playlistId, int songId)
    {
        await using var db = Context(user);
        return await PlaylistsEndpoints.RemoveSong(
            playlistId, songId, db, Accessor(user), TestLibraryScope.For(user), new TestOwnerLookupService(),
            new LibraryPlaylistExportQueue(), default);
    }

    private static TestCurrentUserAccessor Accessor(CurrentUser user) => new(user);

    private MusicHoarderDbContext Context(CurrentUser user, params IInterceptor[] interceptors) => new(
        new DbContextOptionsBuilder<MusicHoarderDbContext>(_options).AddInterceptors(interceptors).Options,
        new TestCurrentUserAccessor(user));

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
        StorageMode storage = StorageMode.Hosted, string excluded = "", params IInterceptor[] interceptors)
    {
        await using var db = Context(user, interceptors);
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

    private async Task SeedSong(Guid ownerId, int id, string artist, string title, string? fileName = null)
    {
        await using var db = new MusicHoarderDbContext(_options);
        db.Songs.Add(new SongMetadata
        {
            Id = id,
            OwnerUserId = ownerId,
            SourcePath = $"/music/{id}.mp3",
            FileName = fileName ?? $"{title}.mp3",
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

    private async Task SeedItem(Guid ownerId, string artist, string title, Action<WishlistItem>? set = null)
    {
        await using var db = new MusicHoarderDbContext(_options);
        var item = new WishlistItem { OwnerUserId = ownerId, Artist = artist, Title = title };
        set?.Invoke(item);
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();
    }
}
