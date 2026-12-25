using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Sharing;
using static MusicHoarder.Api.Endpoints.PlaylistsEndpoints;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>
/// Playlists made here, and the ones that follow a collected Spotify/Deezer/YouTube playlist. What is
/// under test is mostly what a playlist PLAYS: the synced tracks in the remote order (including ones
/// another source wishlisted first), the additions after them, merges and deletions followed, and a
/// member's playlist never reaching past their grants.
/// </summary>
public class PlaylistsEndpointsTests
{
    // --- Playlists made here ---------------------------------------------------------------------

    [Fact]
    public async Task Create_then_list_plays_the_songs_in_the_order_given()
    {
        var options = NewOptions();
        await SeedSongs(options, Song(1, "Daft Punk", "Discovery", "One More Time"), Song(2, "Justice", "Cross", "Genesis"));

        await using var db = Context(options, Admin);
        var created = Value<PlaylistDto>(await Create(db, Admin, "Road trip", 2, 1, 99));

        Assert.Equal("Road trip", created.Name);
        Assert.Null(created.Source);
        Assert.Equal([2, 1], created.SongIds);   // 99 is nobody's song and is dropped
        Assert.Equal([2, 1], created.AddedSongIds);
        Assert.True(created.ExportToLibrary);

        var list = Value<PlaylistsResponse>(await List(db, Admin));
        Assert.True(list.CanExport);
        Assert.Equal([2, 1], Assert.Single(list.Playlists).SongIds);
    }

    [Fact]
    public async Task Create_needs_a_name()
    {
        var options = NewOptions();
        await using var db = Context(options, Admin);

        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(await Create(db, Admin, "   ")));
    }

    [Fact]
    public async Task Add_appends_and_skips_songs_already_on_the_playlist()
    {
        var options = NewOptions();
        await SeedSongs(options, Song(1, "A", "X", "One"), Song(2, "A", "X", "Two"), Song(3, "A", "X", "Three"));
        await using var db = Context(options, Admin);
        var id = Value<PlaylistDto>(await Create(db, Admin, "Mix", 1)).Id;

        var result = Value<PlaylistSongsResult>(await Add(db, Admin, id, 3, 1, 2));

        Assert.Equal(2, result.Added);
        Assert.Equal(1, result.AlreadyPresent);
        Assert.Equal([1, 3, 2], result.Playlist.SongIds);
    }

    [Fact]
    public async Task Remove_and_reorder_change_only_the_additions()
    {
        var options = NewOptions();
        await SeedSongs(options, Song(1, "A", "X", "One"), Song(2, "A", "X", "Two"), Song(3, "A", "X", "Three"));
        await using var db = Context(options, Admin);
        var id = Value<PlaylistDto>(await Create(db, Admin, "Mix", 1, 2, 3)).Id;

        var reordered = Value<PlaylistDto>(await PlaylistsEndpoints.ReorderSongs(
            id, new PlaylistSongsRequest([3, 1, 2]), db, Accessor(Admin), Scope(Admin), Owner, new LibraryPlaylistExportQueue(), default));
        Assert.Equal([3, 1, 2], reordered.SongIds);

        var removed = Value<PlaylistDto>(await PlaylistsEndpoints.RemoveSong(
            id, 1, db, Accessor(Admin), Scope(Admin), Owner, new LibraryPlaylistExportQueue(), default));
        Assert.Equal([3, 2], removed.SongIds);
    }

    [Fact]
    public async Task Batch_remove_deletes_matching_entries_and_reports_counts()
    {
        var options = NewOptions();
        await SeedSongs(options,
            Song(1, "A", "X", "One"),
            Song(2, "A", "X", "Two"),
            Song(3, "A", "X", "Three"),
            Song(4, "A", "X", "Four"));
        await using var db = Context(options, Admin);
        var id = Value<PlaylistDto>(await Create(db, Admin, "Mix", 1, 2, 3, 4)).Id;

        var result = Value<PlaylistRemoveSongsResult>(await RemoveBatch(db, Admin, id, 2, 4, 99));

        Assert.Equal(2, result.Removed);
        Assert.Equal(1, result.Skipped);
        Assert.Equal([1, 3], result.Playlist.SongIds);
        Assert.Equal([1, 3], result.Playlist.AddedSongIds);
    }

    [Fact]
    public async Task Batch_remove_preserves_remote_synced_tracks_and_removes_added_subset()
    {
        var options = NewOptions();
        await SeedSongs(options,
            Song(10, "A", "X", "Synced 1"),
            Song(11, "A", "X", "Synced 2"),
            Song(20, "B", "Y", "Added 1"),
            Song(21, "B", "Y", "Added 2"));
        int sourceId;
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var roadSource = Source(WishlistSourceType.Playlist, "Road trip", recorded: true, spotifyPlaylistId: "pl-batch");
            seed.WishlistSources.Add(roadSource);
            await seed.SaveChangesAsync();
            sourceId = roadSource.Id;

            var a = Item(roadSource.Id, "a", downloadedSongId: 10);
            var b = Item(roadSource.Id, "b", downloadedSongId: 11);
            seed.WishlistItems.AddRange(a, b);
            await seed.SaveChangesAsync();
            seed.WishlistSourceTracks.AddRange(
                new WishlistSourceTrack { WishlistSourceId = roadSource.Id, Position = 0, WishlistItemId = a.Id },
                new WishlistSourceTrack { WishlistSourceId = roadSource.Id, Position = 1, WishlistItemId = b.Id });
            await seed.SaveChangesAsync();
        }

        await using var db = Context(options, Admin);
        var road = Value<PlaylistsResponse>(await List(db, Admin)).Playlists.Single(p => p.Source?.Id == sourceId);
        Value<PlaylistSongsResult>(await Add(db, Admin, road.Id, 20, 21));

        var result = Value<PlaylistRemoveSongsResult>(await RemoveBatch(db, Admin, road.Id, 10, 20, 21));

        Assert.Equal(2, result.Removed);
        Assert.Equal(1, result.Skipped);
        Assert.Equal([10, 11], result.Playlist.SongIds);
        Assert.Empty(result.Playlist.AddedSongIds);
    }

    [Fact]
    public async Task Batch_remove_resolves_merged_duplicate_song_ids()
    {
        var options = NewOptions();
        await SeedSongs(options,
            Song(1, "A", "X", "Keeper"),
            Song(2, "A", "X", "Dup"),
            Song(3, "A", "X", "Other"));
        await using (var setup = Context(options, Admin))
        {
            Value<PlaylistDto>(await Create(setup, Admin, "Mix", 2, 3));
        }
        await using (var raw = new MusicHoarderDbContext(options))
        {
            (await raw.Songs.SingleAsync(s => s.Id == 2)).MarkAsDuplicate(1, DuplicateFlagOwner.Detection);
            await raw.SaveChangesAsync();
        }

        await using var db = Context(options, Admin);
        var playlist = Assert.Single(Value<PlaylistsResponse>(await List(db, Admin)).Playlists);
        Assert.Equal([1, 3], playlist.SongIds);

        var result = Value<PlaylistRemoveSongsResult>(await RemoveBatch(db, Admin, playlist.Id, 1));
        Assert.Equal(1, result.Removed);
        Assert.Equal(0, result.Skipped);
        Assert.Equal([3], result.Playlist.SongIds);
    }

    [Fact]
    public async Task Batch_remove_enforces_ownership_and_request_limits()
    {
        var options = NewOptions();
        await SeedSongs(options, Song(1, "A", "X", "One"));
        int adminPlaylistId;
        await using (var adminDb = Context(options, Admin))
        {
            adminPlaylistId = Value<PlaylistDto>(await Create(adminDb, Admin, "Admin Mix", 1)).Id;
            Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(await RemoveBatch(adminDb, Admin, adminPlaylistId)));
            var overLimit = Enumerable.Range(1, PlaylistsEndpoints.MaxSongsPerRequest + 1).ToArray();
            Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(await RemoveBatch(adminDb, Admin, adminPlaylistId, overLimit)));
        }

        await using var memberDb = Context(options, Member);
        Assert.Equal(StatusCodes.Status404NotFound, StatusOf(await RemoveBatch(memberDb, Member, adminPlaylistId, 1)));
    }

    [Fact]
    public async Task A_deleted_song_drops_out_and_a_merged_duplicate_plays_its_keeper()
    {
        var options = NewOptions();
        await SeedSongs(options, Song(1, "A", "X", "One"), Song(2, "A", "X", "Two"), Song(3, "A", "X", "Two (dup)"));
        await using (var setup = Context(options, Admin))
        {
            Value<PlaylistDto>(await Create(setup, Admin, "Mix", 1, 3));
        }
        await using (var raw = new MusicHoarderDbContext(options))
        {
            (await raw.Songs.SingleAsync(s => s.Id == 1)).SoftDelete();
            (await raw.Songs.SingleAsync(s => s.Id == 3)).MarkAsDuplicate(2, DuplicateFlagOwner.Detection);
            await raw.SaveChangesAsync();
        }

        await using var db = Context(options, Admin);
        var playlist = Assert.Single(Value<PlaylistsResponse>(await List(db, Admin)).Playlists);
        Assert.Equal([2], playlist.SongIds);

        // The client removes what it plays — the keeper — and that removes the entry for the duplicate.
        var removed = Value<PlaylistDto>(await PlaylistsEndpoints.RemoveSong(
            playlist.Id, 2, db, Accessor(Admin), Scope(Admin), Owner, new LibraryPlaylistExportQueue(), default));
        Assert.Empty(removed.SongIds);
    }

    [Fact]
    public async Task Delete_removes_the_playlist_and_its_exported_file()
    {
        var options = NewOptions();
        await using var db = Context(options, Admin);
        var id = Value<PlaylistDto>(await Create(db, Admin, "Mix")).Id;
        var row = await db.Playlists.SingleAsync();
        row.ExportFilePath = "/music/Playlists/Mix.m3u8";
        await db.SaveChangesAsync();
        var exporter = new RecordingExporter();
        var coverStore = new RecordingCoverStore();
        row.CoverImagePath = "/covers/playlist-1.jpg";
        await db.SaveChangesAsync();

        var result = await PlaylistsEndpoints.DeletePlaylist(id, db, exporter, coverStore, default);

        Assert.Equal(StatusCodes.Status200OK, StatusOf(result));
        Assert.Empty(await db.Playlists.ToListAsync());
        Assert.Equal(["/music/Playlists/Mix.m3u8"], exporter.Removed);
        Assert.Equal(["/covers/playlist-1.jpg"], coverStore.Deleted);
    }

    [Fact]
    public async Task Switching_export_off_removes_the_file()
    {
        var options = NewOptions();
        await using var db = Context(options, Admin);
        var id = Value<PlaylistDto>(await Create(db, Admin, "Mix")).Id;
        (await db.Playlists.SingleAsync()).ExportFilePath = "/music/Playlists/Mix.m3u8";
        await db.SaveChangesAsync();
        var exporter = new RecordingExporter();

        var dto = Value<PlaylistDto>(await PlaylistsEndpoints.UpdatePlaylist(
            id, new UpdatePlaylistRequest(null, false), db, Accessor(Admin), Scope(Admin), Owner, exporter,
            new LibraryPlaylistExportQueue(), default));

        Assert.False(dto.ExportToLibrary);
        Assert.Equal(["/music/Playlists/Mix.m3u8"], exporter.Removed);
        Assert.Null((await db.Playlists.SingleAsync()).ExportFilePath);
    }

    // --- Playlists that follow a collected source ------------------------------------------------

    [Fact]
    public async Task A_collected_playlist_plays_its_tracks_in_remote_order_then_the_additions()
    {
        var options = NewOptions();
        await SeedSongs(options,
            Song(10, "A", "X", "Owned via Liked Songs"),
            Song(11, "A", "X", "Downloaded"),
            Song(12, "A", "X", "Owned, not processed yet"),
            Song(20, "B", "Y", "Added here"));
        int sourceId;
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var liked = Source(WishlistSourceType.LikedSongs, "Liked Songs", recorded: false);
            var roadSource = Source(WishlistSourceType.Playlist, "Road trip", recorded: true, spotifyPlaylistId: "pl");
            seed.WishlistSources.AddRange(liked, roadSource);
            await seed.SaveChangesAsync();
            sourceId = roadSource.Id;

            // "a" came in through Liked Songs first — the playlist still plays it.
            var a = Item(liked.Id, "a", downloadedSongId: 10);
            var b = Item(roadSource.Id, "b", downloadedSongId: 11);
            var c = Item(roadSource.Id, "c", downloadedSongId: null);  // still on the wishlist
            var d = Item(roadSource.Id, "d", downloadedSongId: null);  // owned; the worker has not reached it
            seed.WishlistItems.AddRange(a, b, c, d);
            await seed.SaveChangesAsync();
            seed.SpotifyTrackLibraryMatches.Add(new SpotifyTrackLibraryMatch
            {
                OwnerUserId = TestUsers.OwnerId,
                SpotifyTrackId = "d",
                MatchStatus = (int)ComparisonMatchStatus.InLibrary,
                MatchedSongId = 12,
                UpdatedAtUtc = DateTime.UtcNow,
            });
            var order = new[] { b, a, c, d };
            for (var i = 0; i < order.Length; i++)
                seed.WishlistSourceTracks.Add(new WishlistSourceTrack { WishlistSourceId = roadSource.Id, Position = i, WishlistItemId = order[i].Id });
            await seed.SaveChangesAsync();
        }

        await using var db = Context(options, Admin);
        var road = Value<PlaylistsResponse>(await List(db, Admin)).Playlists.Single(p => p.Source?.Id == sourceId);
        Assert.Equal("Road trip", road.Name);
        Assert.Equal("spotifyPlaylist", road.Source!.Type);
        Assert.Equal("https://open.spotify.com/playlist/pl", road.Source.Url);
        Assert.False(road.ExportToLibrary);
        Assert.Equal([11, 10, 12], road.SongIds);
        Assert.Equal(1, road.MissingCount);

        var added = Value<PlaylistSongsResult>(await Add(db, Admin, road.Id, 20, 10));
        Assert.Equal(1, added.Added);
        Assert.Equal(1, added.AlreadyPresent);  // 10 is already a synced track
        Assert.Equal([11, 10, 12, 20], added.Playlist.SongIds);
        Assert.Equal([20], added.Playlist.AddedSongIds);

        // A synced track is the remote playlist's to remove.
        var removeSynced = await PlaylistsEndpoints.RemoveSong(
            road.Id, 11, db, Accessor(Admin), Scope(Admin), Owner, new LibraryPlaylistExportQueue(), default);
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(removeSynced));

        // It is named after its source, and goes with it.
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(await PlaylistsEndpoints.UpdatePlaylist(
            road.Id, new UpdatePlaylistRequest("Renamed", null), db, Accessor(Admin), Scope(Admin), Owner,
            new RecordingExporter(), new LibraryPlaylistExportQueue(), default)));
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(await PlaylistsEndpoints.DeletePlaylist(
            road.Id, db, new RecordingExporter(), new RecordingCoverStore(), default)));
    }

    [Fact]
    public async Task A_source_whose_tracklist_was_never_recorded_plays_the_items_it_introduced()
    {
        var options = NewOptions();
        await SeedSongs(options, Song(10, "A", "X", "Older like"), Song(11, "A", "X", "Newer like"));
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var likedSource = Source(WishlistSourceType.LikedSongs, "Liked Songs", recorded: false);
            seed.WishlistSources.Add(likedSource);
            await seed.SaveChangesAsync();
            seed.WishlistItems.AddRange(
                Item(likedSource.Id, "old", downloadedSongId: 10, addedAt: new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
                Item(likedSource.Id, "new", downloadedSongId: 11, addedAt: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
            await seed.SaveChangesAsync();
        }

        await using var db = Context(options, Admin);
        var liked = Assert.Single(Value<PlaylistsResponse>(await List(db, Admin)).Playlists);

        // Liked Songs reads newest first, as on Spotify.
        Assert.Equal([11, 10], liked.SongIds);
        Assert.Equal("spotifyLiked", liked.Source!.Type);
    }

    [Fact]
    public async Task Listing_twice_gives_a_source_one_playlist()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.WishlistSources.Add(Source(WishlistSourceType.YouTubePlaylist, "Cool music", recorded: true, youTubePlaylistId: "PL1"));
            await seed.SaveChangesAsync();
        }

        await using var db = Context(options, Admin);
        await List(db, Admin);
        var second = Value<PlaylistsResponse>(await List(db, Admin));

        var playlist = Assert.Single(second.Playlists);
        Assert.Equal("https://www.youtube.com/playlist?list=PL1", playlist.Source!.Url);
        Assert.Single(await db.Playlists.ToListAsync());
    }

    [Fact]
    public async Task Removing_a_source_keeps_its_playlist_only_if_songs_were_added_here()
    {
        var options = NewOptions();
        await SeedSongs(options, Song(10, "A", "X", "Synced"), Song(20, "B", "Y", "Added here"));
        int keptSourceId, droppedSourceId;
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var kept = Source(WishlistSourceType.Playlist, "Kept", recorded: true, spotifyPlaylistId: "k");
            var dropped = Source(WishlistSourceType.Playlist, "Dropped", recorded: true, spotifyPlaylistId: "d");
            seed.WishlistSources.AddRange(kept, dropped);
            await seed.SaveChangesAsync();
            keptSourceId = kept.Id;
            droppedSourceId = dropped.Id;
            var item = Item(kept.Id, "s", downloadedSongId: 10);
            seed.WishlistItems.Add(item);
            await seed.SaveChangesAsync();
            seed.WishlistSourceTracks.Add(new WishlistSourceTrack { WishlistSourceId = kept.Id, Position = 0, WishlistItemId = item.Id });
            await seed.SaveChangesAsync();
        }
        await using (var db = Context(options, Admin))
        {
            var lists = Value<PlaylistsResponse>(await List(db, Admin)).Playlists;
            await Add(db, Admin, lists.Single(p => p.Source?.Id == keptSourceId).Id, 20);
        }

        await using (var db = new MusicHoarderDbContext(options))
        {
            foreach (var id in new[] { keptSourceId, droppedSourceId })
            {
                var source = await db.WishlistSources.SingleAsync(s => s.Id == id);
                await PlaylistSources.DetachAsync(db, source, default);
                db.WishlistSources.Remove(source);
                await db.SaveChangesAsync();
            }
        }

        await using var verify = Context(options, Admin);
        var remaining = Assert.Single(Value<PlaylistsResponse>(await List(verify, Admin)).Playlists);
        Assert.Equal("Kept", remaining.Name);
        Assert.Null(remaining.Source);
        // It plays what it played: the synced track, frozen in, then the addition.
        Assert.Equal([10, 20], remaining.SongIds);
    }

    // --- Members -----------------------------------------------------------------------------------

    [Fact]
    public async Task A_member_playlist_holds_only_songs_shared_with_them_and_loses_them_when_the_grant_goes()
    {
        var options = NewOptions();
        await SeedSongs(options, Song(1, "Daft Punk", "Discovery", "One More Time"), Song(2, "Justice", "Cross", "Genesis"));
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.LibraryShareGrants.Add(new LibraryShareGrant
            {
                OwnerUserId = TestUsers.OwnerId,
                GranteeUserId = TestUsers.FriendId,
                Scope = ShareGrantScope.Album,
                ArtistKey = "daft punk",
                AlbumKey = "discovery",
                CreatedAtUtc = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        await using (var db = Context(options, Member))
        {
            var created = Value<PlaylistDto>(await Create(db, Member, "Mine", 1, 2));
            Assert.Equal([1], created.SongIds);  // 2 was never shared with them

            var list = Value<PlaylistsResponse>(await List(db, Member));
            Assert.False(list.CanExport);
            Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await PlaylistsEndpoints.UpdatePlaylist(
                created.Id, new UpdatePlaylistRequest(null, true), db, Accessor(Member), Scope(Member), Owner,
                new RecordingExporter(), new LibraryPlaylistExportQueue(), default)));
        }

        // The admin cannot see a member's playlist, nor a member the admin's.
        await using (var admin = Context(options, Admin))
        {
            Assert.Empty(Value<PlaylistsResponse>(await List(admin, Admin)).Playlists);
            var adminsOwn = Value<PlaylistDto>(await Create(admin, Admin, "Admin's", 1));
            await using var member = Context(options, Member);
            Assert.Equal(StatusCodes.Status404NotFound, StatusOf(await PlaylistsEndpoints.GetPlaylist(adminsOwn.Id, member, Scope(Member), default)));
        }

        await using (var revoke = new MusicHoarderDbContext(options))
        {
            revoke.LibraryShareGrants.RemoveRange(revoke.LibraryShareGrants);
            await revoke.SaveChangesAsync();
        }

        await using var after = Context(options, Member);
        Assert.Empty(Assert.Single(Value<PlaylistsResponse>(await List(after, Member)).Playlists).SongIds);
    }

    // --- Source playlists and the listing ---------------------------------------------------------

    [Theory]
    [InlineData(WishlistSourceType.LikedSongs, null, "spotifyLiked", "https://open.spotify.com/collection/tracks")]
    [InlineData(WishlistSourceType.Playlist, "a b/c", "spotifyPlaylist", "https://open.spotify.com/playlist/a%20b%2Fc")]
    [InlineData(WishlistSourceType.Playlist, null, "spotifyPlaylist", null)]
    [InlineData(WishlistSourceType.SpotifyArchivePlaylist, "arch", "spotifyPlaylist", "https://open.spotify.com/playlist/arch")]
    [InlineData(WishlistSourceType.DeezerPlaylist, "908622995", "deezer", "https://www.deezer.com/playlist/908622995")]
    [InlineData(WishlistSourceType.DeezerPlaylist, " ", "deezer", null)]
    [InlineData(WishlistSourceType.YouTubePlaylist, "PL1", "youtube", "https://www.youtube.com/playlist?list=PL1")]
    public async Task A_source_playlist_describes_its_source_type_and_link(
        WishlistSourceType type, string? remoteId, string expectedType, string? expectedUrl)
    {
        var options = NewOptions();
        var lastSynced = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.WishlistSources.Add(new WishlistSource
            {
                OwnerUserId = TestUsers.OwnerId,
                SourceType = type,
                SpotifyPlaylistId = type is WishlistSourceType.Playlist or WishlistSourceType.SpotifyArchivePlaylist ? remoteId : null,
                DeezerPlaylistId = type == WishlistSourceType.DeezerPlaylist ? remoteId : null,
                YouTubePlaylistId = type == WishlistSourceType.YouTubePlaylist ? remoteId : null,
                Name = "Followed",
                ImageUrl = "https://img.example/cover.jpg",
                AutoSync = true,
                LastSyncedAtUtc = lastSynced,
                CreatedAtUtc = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        await using var db = Context(options, Admin);
        var listed = Assert.Single(Value<PlaylistsResponse>(await List(db, Admin)).Playlists);
        var source = listed.Source!;
        Assert.Equal(expectedType, source.Type);
        Assert.Equal(expectedUrl, source.Url);
        Assert.Equal("Followed", source.Name);
        Assert.Equal("https://img.example/cover.jpg", source.ImageUrl);
        Assert.True(source.AutoSync);
        Assert.Equal(lastSynced, source.LastSyncedAtUtc);

        // Reading one playlist describes its source the same way as the listing does.
        var single = Value<PlaylistDto>(await PlaylistsEndpoints.GetPlaylist(listed.Id, db, Scope(Admin), default));
        Assert.Equal(source, single.Source);
    }

    [Fact]
    public async Task A_source_playlist_is_named_after_its_source_and_keeps_its_own_name_when_the_source_has_none()
    {
        var options = NewOptions();
        int renamedId, blankId;
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var renamed = Source(WishlistSourceType.Playlist, "Before", recorded: true, spotifyPlaylistId: "r");
            var blank = Source(WishlistSourceType.Playlist, "Original", recorded: true, spotifyPlaylistId: "b");
            seed.WishlistSources.AddRange(renamed, blank);
            await seed.SaveChangesAsync();
            renamedId = renamed.Id;
            blankId = blank.Id;
        }
        await using (var db = Context(options, Admin))
            await List(db, Admin);

        await using (var edit = new MusicHoarderDbContext(options))
        {
            (await edit.WishlistSources.SingleAsync(s => s.Id == renamedId)).Name = "After";
            (await edit.WishlistSources.SingleAsync(s => s.Id == blankId)).Name = "  ";
            await edit.SaveChangesAsync();
        }

        await using var verify = Context(options, Admin);
        var lists = Value<PlaylistsResponse>(await List(verify, Admin)).Playlists;
        var renamedList = lists.Single(p => p.Source!.Id == renamedId);
        var blankList = lists.Single(p => p.Source!.Id == blankId);
        Assert.Equal("After", renamedList.Name);
        Assert.Equal("Original", blankList.Name);
        Assert.Equal("After", Value<PlaylistDto>(await PlaylistsEndpoints.GetPlaylist(renamedList.Id, verify, Scope(Admin), default)).Name);
        Assert.Equal("Original", Value<PlaylistDto>(await PlaylistsEndpoints.GetPlaylist(blankList.Id, verify, Scope(Admin), default)).Name);
    }

    [Fact]
    public async Task A_source_collected_after_the_first_listing_gets_its_playlist_on_the_next()
    {
        var options = NewOptions();
        var firstCreated = new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var first = Source(WishlistSourceType.Playlist, "First", recorded: true, spotifyPlaylistId: "1");
            first.CreatedAtUtc = firstCreated;
            seed.WishlistSources.Add(first);
            await seed.SaveChangesAsync();
        }
        await using (var db = Context(options, Admin))
            Assert.Single(Value<PlaylistsResponse>(await List(db, Admin)).Playlists);

        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.WishlistSources.Add(Source(WishlistSourceType.YouTubePlaylist, "Second", recorded: true, youTubePlaylistId: "PL2"));
            await seed.SaveChangesAsync();
        }

        await using var verify = Context(options, Admin);
        var lists = Value<PlaylistsResponse>(await List(verify, Admin)).Playlists;
        Assert.Equal(["First", "Second"], lists.Select(p => p.Name));
        Assert.All(lists, p => Assert.False(p.ExportToLibrary));

        var rows = await verify.Playlists.OrderBy(p => p.Id).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal(TestUsers.OwnerId, r.OwnerUserId));
        // A source's playlist dates from when the source was collected.
        Assert.Equal(firstCreated, rows[0].CreatedAtUtc);
    }

    [Fact]
    public async Task Listing_gives_playlists_only_to_the_callers_own_sources()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var own = Source(WishlistSourceType.Playlist, "Admin's", recorded: true, spotifyPlaylistId: "a");
            var members = Source(WishlistSourceType.Playlist, "Member's", recorded: true, spotifyPlaylistId: "m");
            members.OwnerUserId = TestUsers.FriendId;
            var demos = Source(WishlistSourceType.Playlist, "Demo's", recorded: true, spotifyPlaylistId: "d");
            demos.OwnerUserId = TestUsers.DemoId;
            seed.WishlistSources.AddRange(own, members, demos);
            await seed.SaveChangesAsync();
        }

        await using (var admin = Context(options, Admin))
        {
            var lists = Value<PlaylistsResponse>(await List(admin, Admin)).Playlists;
            Assert.Equal(["Admin's"], lists.Select(p => p.Name));
        }
        await using (var all = new MusicHoarderDbContext(options))
        {
            var row = Assert.Single(await all.Playlists.ToListAsync());
            Assert.Equal(TestUsers.OwnerId, row.OwnerUserId);
        }

        await using (var member = Context(options, Member))
            Assert.Equal(["Member's"], Value<PlaylistsResponse>(await List(member, Member)).Playlists.Select(p => p.Name));

        await using (var all = new MusicHoarderDbContext(options))
        {
            var rows = await all.Playlists.OrderBy(p => p.Id).ToListAsync();
            Assert.Equal([TestUsers.OwnerId, TestUsers.FriendId], rows.Select(r => r.OwnerUserId));
        }
    }

    [Fact]
    public async Task Listing_without_a_signed_in_caller_creates_no_source_playlists()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.WishlistSources.Add(Source(WishlistSourceType.Playlist, "Road trip", recorded: true, spotifyPlaylistId: "pl"));
            await seed.SaveChangesAsync();
        }

        // No request user: the ambient filter is off, so the handler's own guard is what stops it
        // creating rows for sources that are nobody's to claim.
        await using var db = new MusicHoarderDbContext(options);
        var response = Value<PlaylistsResponse>(await PlaylistsEndpoints.ListPlaylists(
            db, new TestCurrentUserAccessor(), TestLibraryScope.For(), Owner, default));

        Assert.Empty(response.Playlists);
        Assert.False(response.CanExport);
        Assert.False(await db.Playlists.AnyAsync());
    }

    [Fact]
    public async Task Listing_orders_by_name_ignoring_case_then_by_id()
    {
        var options = NewOptions();
        await using var db = Context(options, Admin);
        var b = Value<PlaylistDto>(await Create(db, Admin, "beta"));
        var upperA = Value<PlaylistDto>(await Create(db, Admin, "Alpha"));
        var lowerA = Value<PlaylistDto>(await Create(db, Admin, "alpha"));
        var c = Value<PlaylistDto>(await Create(db, Admin, "Charlie"));

        var response = Value<PlaylistsResponse>(await List(db, Admin));

        Assert.Equal([upperA.Id, lowerA.Id, b.Id, c.Id], response.Playlists.Select(p => p.Id));
        Assert.True(response.CanExport);
    }

    // --- M3U playlist import ---------------------------------------------------------------------

    [Fact]
    public async Task Preview_import_returns_matches_and_unmatched_without_writing_to_database()
    {
        var options = NewOptions();
        await SeedSongs(options,
            Song(1, "M83", "Hurry Up", "Midnight City"),
            Song(2, "Kavinsky", "OutRun", "Nightcall"));

        var m3u =
            "#EXTM3U\n" +
            "#EXTINF:243,M83 - Midnight City\n" +
            "/old/library/Midnight City.mp3\n" +
            "#EXTINF:258,Kavinsky - Nightcall\n" +
            "/old/library/renamed.mp3\n" +
            "#EXTINF:210,Unknown - Missing Song\n" +
            "/old/library/missing.mp3\n";

        await using var db = Context(options, Admin);
        var req = MultipartRequest("Late Night Drive.m3u8", Encoding.UTF8.GetBytes(m3u));

        var preview = Value<PlaylistImportPreviewResponse>(await PlaylistsEndpoints.PreviewImport(
            req, new M3uPlaylistParser(), Importer(db, Admin), Accessor(Admin), Hosted, default));

        Assert.Equal("Late Night Drive", preview.SuggestedName);
        Assert.Equal("Late Night Drive.m3u8", preview.FileName);
        Assert.Equal(3, preview.TotalEntries);
        Assert.Equal([1, 2], preview.Matched.Select(m => m.SongId).ToArray());
        Assert.Equal(M3uMatchReasons.FileName, preview.Matched[0].MatchReason);
        Assert.Equal(M3uMatchReasons.Metadata, preview.Matched[1].MatchReason);
        Assert.Equal("Unknown - Missing Song", Assert.Single(preview.Unmatched).DisplayText);
        Assert.Empty(await db.Playlists.ToListAsync());
    }

    [Theory]
    [InlineData("playlist.txt", "#EXTM3U\ntrack.mp3\n")]
    [InlineData("empty.m3u8", "")]
    [InlineData("no-tracks.m3u", "#EXTM3U\n# only comments\n")]
    public async Task Preview_import_rejects_invalid_extension_or_empty_playlist_with_400(string fileName, string content)
    {
        var options = NewOptions();
        await using var db = Context(options, Admin);
        var req = MultipartRequest(fileName, Encoding.UTF8.GetBytes(content));

        var result = await PlaylistsEndpoints.PreviewImport(
            req, new M3uPlaylistParser(), Importer(db, Admin), Accessor(Admin), Hosted, default);

        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(result));
    }

    [Fact]
    public async Task Preview_import_rejects_binary_payload_and_oversized_file_with_400()
    {
        var options = NewOptions();
        await using var db = Context(options, Admin);

        var binaryReq = MultipartRequest("bad.m3u8", [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01]);
        var binaryResult = await PlaylistsEndpoints.PreviewImport(
            binaryReq, new M3uPlaylistParser(), Importer(db, Admin), Accessor(Admin), Hosted, default);
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(binaryResult));

        var oversized = new byte[M3uPlaylistParser.MaxFileSizeBytes + 1];
        Array.Fill(oversized, (byte)'a');
        var oversizedReq = MultipartRequest("huge.m3u8", oversized);
        var oversizedResult = await PlaylistsEndpoints.PreviewImport(
            oversizedReq, new M3uPlaylistParser(), Importer(db, Admin), Accessor(Admin), Hosted, default);
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(oversizedResult));
    }

    [Fact]
    public async Task Import_playlist_creates_ordered_deduplicated_native_playlist_and_queues_export_for_owner()
    {
        var options = NewOptions();
        await SeedSongs(options,
            Song(1, "M83", "Hurry Up", "Midnight City"),
            Song(2, "Kavinsky", "OutRun", "Nightcall"),
            Song(3, "HOME", "Odyssey", "Resonance"));

        await using var db = Context(options, Admin);
        var exportQueue = new LibraryPlaylistExportQueue();

        var result = await ImportM3u(db, Admin, "Late Night Drive", exportQueue,
            "HOME - Resonance", "M83 - Midnight City", "HOME - Resonance", "Kavinsky - Nightcall", "Nobody - Nothing");

        var imported = Value<PlaylistImportResponse>(result);
        var dto = Value<PlaylistDto>(await PlaylistsEndpoints.GetPlaylist(Assert.Single(imported.PlaylistIds), db, Scope(Admin), default));
        Assert.Equal("Late Night Drive", dto.Name);
        Assert.Null(dto.Source);
        Assert.Equal([3, 1, 2], dto.SongIds);
        Assert.Equal([3, 1, 2], dto.AddedSongIds);
        Assert.True(dto.ExportToLibrary);

        // Owner import must signal the export queue immediately.
        var waitTask = exportQueue.WaitAsync(TimeSpan.FromMilliseconds(50), default);
        await waitTask;
        Assert.True(waitTask.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Member_import_scopes_songs_to_grants_and_does_not_queue_owner_export()
    {
        var options = NewOptions();
        await SeedSongs(options,
            Song(1, "Shared Artist", "Shared Album", "Allowed Track"),
            Song(2, "Private Artist", "Private Album", "Hidden Track"));
        await using (var grantDb = new MusicHoarderDbContext(options))
        {
            grantDb.LibraryShareGrants.Add(new LibraryShareGrant
            {
                OwnerUserId = TestUsers.OwnerId,
                GranteeUserId = TestUsers.FriendId,
                Scope = ShareGrantScope.Artist,
                ArtistKey = Api.Matching.TitleNormalizer.NormalizeArtistKey("Shared Artist"),
                CreatedAtUtc = DateTime.UtcNow,
            });
            await grantDb.SaveChangesAsync();
        }

        await using var db = Context(options, Member);
        var exportQueue = new LibraryPlaylistExportQueue();

        var result = await ImportM3u(db, Member, "Member Mix", exportQueue,
            "Shared Artist - Allowed Track", "Private Artist - Hidden Track");

        var imported = Value<PlaylistImportResponse>(result);
        var dto = Value<PlaylistDto>(await PlaylistsEndpoints.GetPlaylist(Assert.Single(imported.PlaylistIds), db, Scope(Member), default));
        Assert.Equal([1], dto.SongIds);

        // Verify the export queue was NOT signaled for a member import.
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var signaled = true;
        try
        {
            await exportQueue.WaitAsync(timeout: null, cts.Token);
        }
        catch (OperationCanceledException)
        {
            signaled = false;
        }
        Assert.False(signaled);
    }

    private static Task<IResult> ImportM3u(
        MusicHoarderDbContext db, CurrentUser user, string name, LibraryPlaylistExportQueue exportQueue, params string[] labels)
    {
        var m3u = "#EXTM3U\n" + string.Concat(labels.Select((l, i) => $"#EXTINF:200,{l}\n/old/{i}.mp3\n"));
        var request = MultipartRequest("list.m3u8", Encoding.UTF8.GetBytes(m3u), ("name", name));
        return PlaylistsEndpoints.ImportPlaylist(
            request, new M3uPlaylistParser(), Importer(db, user), Accessor(user), Owner, Hosted, new JobManager(), exportQueue, default);
    }

    private static ListImporter Importer(MusicHoarderDbContext db, CurrentUser user) =>
        new(db, Accessor(user), Scope(user), new M3uTrackMatcher(), Hosted);

    private static readonly IOptions<MusicEnricherOptions> Hosted =
        Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { StorageMode = StorageMode.Hosted });

    private static HttpRequest MultipartRequest(string fileName, byte[] content, params (string Name, string Value)[] fields)
    {
        const string boundary = "----MusicHoarderTestBoundary";
        var ms = new MemoryStream();
        var header = Encoding.UTF8.GetBytes(
            $"--{boundary}\r\n" +
            $"Content-Disposition: form-data; name=\"file\"; filename=\"{fileName}\"\r\n" +
            "Content-Type: audio/x-mpegurl\r\n\r\n");
        var footer = Encoding.UTF8.GetBytes($"\r\n--{boundary}--\r\n");
        foreach (var (name, value) in fields)
            ms.Write(Encoding.UTF8.GetBytes($"--{boundary}\r\nContent-Disposition: form-data; name=\"{name}\"\r\n\r\n{value}\r\n"));
        ms.Write(header);
        ms.Write(content);
        ms.Write(footer);
        ms.Position = 0;

        var http = new DefaultHttpContext();
        http.Request.Method = HttpMethods.Post;
        http.Request.ContentType = $"multipart/form-data; boundary={boundary}";
        http.Request.ContentLength = ms.Length;
        http.Request.Body = ms;
        return http.Request;
    }

    // --- Description and custom cover ------------------------------------------------------------

    [Fact]
    public async Task Create_and_update_description_normalizes_caps_and_clears_when_blank()
    {
        var options = NewOptions();
        await using var db = Context(options, Admin);

        var created = Value<PlaylistDto>(await PlaylistsEndpoints.CreatePlaylist(
            new CreatePlaylistRequest("Road trip", [], "  Late night highway songs  "),
            db, Accessor(Admin), Scope(Admin), Owner, new LibraryPlaylistExportQueue(), default));
        Assert.Equal("Late night highway songs", created.Description);

        // Exceeding 500 chars is capped.
        var longText = new string('a', 600);
        var capped = Value<PlaylistDto>(await PlaylistsEndpoints.UpdatePlaylist(
            created.Id, new UpdatePlaylistRequest(null, null, longText),
            db, Accessor(Admin), Scope(Admin), Owner, new RecordingExporter(), new LibraryPlaylistExportQueue(), default));
        Assert.Equal(500, capped.Description!.Length);

        // Blank string clears description to null.
        var cleared = Value<PlaylistDto>(await PlaylistsEndpoints.UpdatePlaylist(
            created.Id, new UpdatePlaylistRequest(null, null, "   "),
            db, Accessor(Admin), Scope(Admin), Owner, new RecordingExporter(), new LibraryPlaylistExportQueue(), default));
        Assert.Null(cleared.Description);
    }

    [Fact]
    public async Task Synced_playlist_rejects_description_and_cover_mutations()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.WishlistSources.Add(Source(WishlistSourceType.Playlist, "Spotify Mix", recorded: true, spotifyPlaylistId: "sp1"));
            await seed.SaveChangesAsync();
        }
        await using var db = Context(options, Admin);
        var synced = Assert.Single(Value<PlaylistsResponse>(await List(db, Admin)).Playlists);

        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(await PlaylistsEndpoints.UpdatePlaylist(
            synced.Id, new UpdatePlaylistRequest(null, null, "Custom note"),
            db, Accessor(Admin), Scope(Admin), Owner, new RecordingExporter(), new LibraryPlaylistExportQueue(), default)));

        var coverStore = new RecordingCoverStore();
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(await PlaylistsEndpoints.UploadPlaylistCover(
            synced.Id, CoverUploadRequest(JpegBytes, "cover.jpg"), db, Scope(Admin), coverStore, default)));
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(await PlaylistsEndpoints.DeletePlaylistCover(
            synced.Id, db, Scope(Admin), coverStore, default)));
    }

    [Fact]
    public async Task Upload_replace_get_and_delete_cover_manages_files_and_versioned_urls()
    {
        var options = NewOptions();
        var tempDir = Path.Combine(Path.GetTempPath(), $"mh-playlist-covers-{Guid.NewGuid():N}");
        var coverStore = new PlaylistCoverStore(tempDir, Microsoft.Extensions.Logging.Abstractions.NullLogger<PlaylistCoverStore>.Instance);
        try
        {
            await using var db = Context(options, Admin);
            var created = Value<PlaylistDto>(await Create(db, Admin, "Night Drive"));
            Assert.Null(created.CoverUrl);

            // GET before upload returns 404.
            var missingCtx = new DefaultHttpContext();
            Assert.Equal(StatusCodes.Status404NotFound, StatusOf(await PlaylistsEndpoints.GetPlaylistCover(
                created.Id, missingCtx, db, coverStore, default)));

            // Upload JPEG.
            var uploaded = Value<PlaylistDto>(await PlaylistsEndpoints.UploadPlaylistCover(
                created.Id, CoverUploadRequest(JpegBytes, "art.jpg"), db, Scope(Admin), coverStore, default));
            Assert.StartsWith($"/api/playlists/{created.Id}/cover?v=", uploaded.CoverUrl);
            var jpgPath = (await db.Playlists.AsNoTracking().SingleAsync(p => p.Id == created.Id)).CoverImagePath!;
            Assert.EndsWith(".jpg", jpgPath);
            Assert.True(File.Exists(jpgPath));

            // GET with ?v= serves file with immutable cache header.
            var getCtx = new DefaultHttpContext();
            getCtx.Request.QueryString = new QueryString("?v=123");
            var fileResult = await PlaylistsEndpoints.GetPlaylistCover(created.Id, getCtx, db, coverStore, default);
            Assert.Equal(StatusCodes.Status200OK, StatusOf(fileResult));
            Assert.Equal("private, max-age=31536000, immutable", getCtx.Response.Headers.CacheControl.ToString());

            // Replace with PNG deletes the previous .jpg file.
            var replaced = Value<PlaylistDto>(await PlaylistsEndpoints.UploadPlaylistCover(
                created.Id, CoverUploadRequest(PngBytes, "art.png"), db, Scope(Admin), coverStore, default));
            var pngPath = (await db.Playlists.AsNoTracking().SingleAsync(p => p.Id == created.Id)).CoverImagePath!;
            Assert.EndsWith(".png", pngPath);
            Assert.True(File.Exists(pngPath));
            Assert.False(File.Exists(jpgPath));
            Assert.NotEqual(uploaded.CoverUrl, replaced.CoverUrl);

            // DELETE removes the cover file and clears CoverUrl.
            var deleted = Value<PlaylistDto>(await PlaylistsEndpoints.DeletePlaylistCover(
                created.Id, db, Scope(Admin), coverStore, default));
            Assert.Null(deleted.CoverUrl);
            Assert.False(File.Exists(pngPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Upload_cover_rejects_invalid_mime_and_oversized_files()
    {
        var options = NewOptions();
        await using var db = Context(options, Admin);
        var created = Value<PlaylistDto>(await Create(db, Admin, "Mix"));
        var coverStore = new RecordingCoverStore();

        var nonImage = Encoding.UTF8.GetBytes("definitely not an image");
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(await PlaylistsEndpoints.UploadPlaylistCover(
            created.Id, CoverUploadRequest(nonImage, "notes.txt"), db, Scope(Admin), coverStore, default)));

        var tooLarge = new byte[PlaylistsEndpoints.MaxCoverUploadBytes + 1];
        tooLarge[0] = 0xFF;
        tooLarge[1] = 0xD8;
        tooLarge[2] = 0xFF;
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, StatusOf(await PlaylistsEndpoints.UploadPlaylistCover(
            created.Id, CoverUploadRequest(tooLarge, "huge.jpg"), db, Scope(Admin), coverStore, default)));
    }

    [Fact]
    public async Task Member_can_manage_own_playlist_cover_and_cannot_touch_admins_playlist()
    {
        var options = NewOptions();
        var coverStore = new RecordingCoverStore();
        int adminPlaylistId, memberPlaylistId;

        await using (var adminDb = Context(options, Admin))
            adminPlaylistId = Value<PlaylistDto>(await Create(adminDb, Admin, "Admin Mix")).Id;

        await using (var memberDb = Context(options, Member))
        {
            memberPlaylistId = Value<PlaylistDto>(await Create(memberDb, Member, "Member Mix")).Id;

            // Member can upload & delete cover on own playlist.
            var uploaded = Value<PlaylistDto>(await PlaylistsEndpoints.UploadPlaylistCover(
                memberPlaylistId, CoverUploadRequest(PngBytes, "art.png"), memberDb, Scope(Member), coverStore, default));
            Assert.NotNull(uploaded.CoverUrl);

            // Member gets 404 on admin's playlist.
            Assert.Equal(StatusCodes.Status404NotFound, StatusOf(await PlaylistsEndpoints.UploadPlaylistCover(
                adminPlaylistId, CoverUploadRequest(PngBytes, "art.png"), memberDb, Scope(Member), coverStore, default)));
            Assert.Equal(StatusCodes.Status404NotFound, StatusOf(await PlaylistsEndpoints.DeletePlaylistCover(
                adminPlaylistId, memberDb, Scope(Member), coverStore, default)));
        }
    }

    private static readonly byte[] JpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
    private static readonly byte[] PngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static HttpRequest CoverUploadRequest(byte[] bytes, string fileName)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.ContentType = "multipart/form-data; boundary=----test";
        var formFile = new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", fileName);
        var files = new FormFileCollection { formFile };
        ctx.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>(), files);
        return ctx.Request;
    }

    // --- helpers -----------------------------------------------------------------------------------

    private static CurrentUser Admin => new(TestUsers.OwnerId, "admin@test.local", UserRole.Admin, "Admin");

    private static CurrentUser Member =>
        new(TestUsers.FriendId, "member@test.local", UserRole.Member, "Member", Capability.TrackListening);

    private static readonly TestOwnerLookupService Owner = new();

    private static TestCurrentUserAccessor Accessor(CurrentUser user) => new(user);

    private static Api.Sharing.ILibraryScopeResolver Scope(CurrentUser user) => TestLibraryScope.For(user);

    private static Task<IResult> Create(MusicHoarderDbContext db, CurrentUser user, string name, params int[] songIds) =>
        PlaylistsEndpoints.CreatePlaylist(
            new CreatePlaylistRequest(name, songIds), db, Accessor(user), Scope(user), Owner, new LibraryPlaylistExportQueue(), default);

    private static Task<IResult> List(MusicHoarderDbContext db, CurrentUser user) =>
        PlaylistsEndpoints.ListPlaylists(db, Accessor(user), Scope(user), Owner, default);

    private static Task<IResult> Add(MusicHoarderDbContext db, CurrentUser user, int id, params int[] songIds) =>
        PlaylistsEndpoints.AddSongs(
            id, new PlaylistSongsRequest(songIds), db, Accessor(user), Scope(user), Owner, new LibraryPlaylistExportQueue(), default);

    private static Task<IResult> RemoveBatch(MusicHoarderDbContext db, CurrentUser user, int id, params int[] songIds) =>
        PlaylistsEndpoints.RemoveSongs(
            id, new PlaylistSongsRequest(songIds), db, Accessor(user), Scope(user), Owner, new LibraryPlaylistExportQueue(), default);

    private static DbContextOptions<MusicHoarderDbContext> NewOptions() =>
        new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

    private static MusicHoarderDbContext Context(DbContextOptions<MusicHoarderDbContext> options, CurrentUser caller) =>
        new(options, new TestCurrentUserAccessor(caller));

    private static T Value<T>(IResult result) =>
        Assert.IsType<T>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);

    private static int StatusOf(IResult result) =>
        (result as IStatusCodeHttpResult)?.StatusCode ?? StatusCodes.Status200OK;

    private static async Task SeedSongs(DbContextOptions<MusicHoarderDbContext> options, params SongMetadata[] songs)
    {
        await using var db = new MusicHoarderDbContext(options);
        db.Songs.AddRange(songs);
        await db.SaveChangesAsync();
    }

    private static SongMetadata Song(int id, string artist, string album, string title) => new()
    {
        Id = id,
        OwnerUserId = TestUsers.OwnerId,
        SourcePath = $"/music/{id}.mp3",
        FileName = $"{title}.mp3",
        Extension = ".mp3",
        FileSizeBytes = 1,
        Artist = artist,
        AlbumArtist = artist,
        Album = album,
        Title = title,
        LibraryBuildStatus = LibraryBuildStatus.Done,
        DestinationPath = $"/dest/{id}.mp3",
        LastModifiedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        IndexedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
    };

    private static WishlistSource Source(
        WishlistSourceType type, string name, bool recorded,
        string? spotifyPlaylistId = null, string? youTubePlaylistId = null) => new()
        {
            OwnerUserId = TestUsers.OwnerId,
            SourceType = type,
            SpotifyPlaylistId = spotifyPlaylistId,
            YouTubePlaylistId = youTubePlaylistId,
            Name = name,
            CreatedAtUtc = DateTime.UtcNow,
            TracksRecordedAtUtc = recorded ? DateTime.UtcNow : null,
        };

    private static WishlistItem Item(int sourceId, string spotifyId, int? downloadedSongId, DateTime? addedAt = null) => new()
    {
        OwnerUserId = TestUsers.OwnerId,
        WishlistSourceId = sourceId,
        SpotifyTrackId = spotifyId,
        Title = spotifyId,
        Artist = "Artist",
        SpotifyAddedAtUtc = addedAt,
        DownloadedSongId = downloadedSongId,
        Status = downloadedSongId is null ? WishlistItemStatus.Pending : WishlistItemStatus.Downloaded,
        CreatedAtUtc = DateTime.UtcNow,
        UpdatedAtUtc = DateTime.UtcNow,
    };

    private sealed class RecordingExporter : ILibraryPlaylistExporter
    {
        public List<string> Removed { get; } = [];

        public Task<LibraryPlaylistExportResult> RunAsync(CancellationToken ct = default) =>
            Task.FromResult(new LibraryPlaylistExportResult(0, 0, 0));

        public Task RemoveFileAsync(string? filePath, CancellationToken ct = default)
        {
            if (filePath is not null) Removed.Add(filePath);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingCoverStore : IPlaylistCoverStore
    {
        public List<string> Deleted { get; } = [];
        public HashSet<string> Stored { get; } = [];

        public Task<string> SaveAsync(int playlistId, byte[] bytes, string contentType, CancellationToken ct)
        {
            var ext = Api.Artwork.CoverArtResolver.ExtensionForContentType(contentType);
            var path = $"/covers/playlist-{playlistId}{ext}";
            Stored.Add(path);
            return Task.FromResult(path);
        }

        public Task DeleteAsync(string? path, CancellationToken ct)
        {
            if (path is not null)
            {
                Deleted.Add(path);
                Stored.Remove(path);
            }
            return Task.CompletedTask;
        }

        public bool Exists(string? path) => path is not null && Stored.Contains(path);
    }
}
