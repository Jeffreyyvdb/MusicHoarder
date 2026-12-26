using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Endpoints;
using MusicHoarder.Api.Tests.Sharing;
using static MusicHoarder.Api.Endpoints.PlaylistsEndpoints;

namespace MusicHoarder.Api.Tests.Playlists;

/// <summary>
/// Per-playlist collaborator roles (Viewer / Editor), owner-only controls, track attribution,
/// and non-collaborator isolation.
/// </summary>
public class PlaylistCollaboratorsTests
{
    private static readonly CurrentUser Alex = new(TestUsers.OwnerId, "alex@test.local", UserRole.Admin, "Alex", CapabilityDefaults.All);
    private static readonly CurrentUser Maya = new(TestUsers.FriendId, "maya@test.local", UserRole.Member, "Maya", CapabilityDefaults.NewMember);
    private static readonly CurrentUser Sam = new(TestUsers.SecondFriendId, "sam@test.local", UserRole.Member, "Sam", CapabilityDefaults.NewMember);
    private static readonly CurrentUser Jordan = new(Guid.Parse("44444444-4444-4444-4444-444444444444"), "jordan@test.local", UserRole.Member, "Jordan", CapabilityDefaults.NewMember);

    private static readonly IOwnerLookupService OwnerLookup = new FixedOwnerLookup(Alex.Id);

    [Fact]
    public async Task Owner_can_invite_update_role_and_remove_collaborators()
    {
        var options = NewOptions();
        await SeedUsersAsync(options, Alex, Maya, Sam, Jordan);

        int playlistId;
        await using (var db = Context(options, Alex))
        {
            var created = Value<PlaylistDto>(await CreatePlaylist(
                new CreatePlaylistRequest("Friday Road Trip", []),
                db, Accessor(Alex), Scope(Alex), OwnerLookup, new LibraryPlaylistExportQueue(), default));
            playlistId = created.Id;
            Assert.Null(created.Role);
            Assert.Null(created.OwnerDisplayName);
            Assert.Null(created.Collaborators);
        }

        // List collaborators before inviting: eligible users includes Maya, Sam, Jordan (not Alex)
        await using (var db = Context(options, Alex))
        {
            var listed = Value<PlaylistCollaboratorsResponse>(await ListCollaborators(playlistId, db, Accessor(Alex), default));
            Assert.Equal("Alex", listed.Owner.DisplayName);
            Assert.Empty(listed.Collaborators);
            Assert.Equal(["Jordan", "Maya", "Sam"], listed.EligibleUsers.Select(u => u.DisplayName).ToList());
        }

        // Invite Maya as Editor and Jordan as Viewer
        await using (var db = Context(options, Alex))
        {
            var afterMaya = Value<PlaylistDto>(await AddCollaborator(
                playlistId, new AddPlaylistCollaboratorRequest(Maya.Id, "editor"),
                db, Accessor(Alex), Scope(Alex), default));
            Assert.Equal("owner", afterMaya.Role);
            Assert.Equal("Alex", afterMaya.OwnerDisplayName);
            Assert.Single(afterMaya.Collaborators!);
            Assert.Equal("Maya", afterMaya.Collaborators![0].DisplayName);
            Assert.Equal("editor", afterMaya.Collaborators![0].Role);

            var afterJordan = Value<PlaylistDto>(await AddCollaborator(
                playlistId, new AddPlaylistCollaboratorRequest(Jordan.Id, "viewer"),
                db, Accessor(Alex), Scope(Alex), default));
            Assert.Equal(2, afterJordan.Collaborators!.Count);
        }

        // Duplicate invite returns 409 Conflict
        await using (var db = Context(options, Alex))
        {
            var dup = await AddCollaborator(
                playlistId, new AddPlaylistCollaboratorRequest(Maya.Id, "viewer"),
                db, Accessor(Alex), Scope(Alex), default);
            Assert.Equal(StatusCodes.Status409Conflict, StatusOf(dup));
        }

        // Switch Jordan from Viewer to Editor
        await using (var db = Context(options, Alex))
        {
            var promoted = Value<PlaylistDto>(await UpdateCollaboratorRole(
                playlistId, Jordan.Id, new UpdatePlaylistCollaboratorRoleRequest("editor"),
                db, Accessor(Alex), Scope(Alex), default));
            var jordanEntry = promoted.Collaborators!.Single(c => c.UserId == Jordan.Id);
            Assert.Equal("editor", jordanEntry.Role);
        }

        // Remove Jordan: immediately disappears from Jordan's GET /api/playlists
        await using (var db = Context(options, Alex))
        {
            var afterRemove = Value<PlaylistDto>(await RemoveCollaborator(
                playlistId, Jordan.Id, db, Accessor(Alex), Scope(Alex), default));
            Assert.Single(afterRemove.Collaborators!);
        }

        await using (var db = Context(options, Jordan))
        {
            var list = Value<PlaylistsResponse>(await ListPlaylists(db, Accessor(Jordan), Scope(Jordan), OwnerLookup, default));
            Assert.Empty(list.Playlists);
            Assert.Equal(StatusCodes.Status404NotFound, StatusOf(await GetPlaylist(playlistId, db, Scope(Jordan), default)));
        }
    }

    [Fact]
    public async Task Editor_can_add_reorder_and_remove_tracks_with_contributor_attribution()
    {
        var options = NewOptions();
        await SeedUsersAsync(options, Alex, Maya);
        await SeedSongsAsync(options,
            TestSongs.New("/music/1.flac", "Midnight Expressway", "Tycho", owner: Alex.Id, id: 1),
            TestSongs.New("/music/2.flac", "Pacific Coastline", "Khruangbin", owner: Alex.Id, id: 2),
            TestSongs.New("/music/3.flac", "Nightcall", "Kavinsky", owner: Alex.Id, id: 3));
        await SeedLibraryGrantAsync(options, Alex.Id, Maya.Id);

        int playlistId;
        await using (var db = Context(options, Alex))
        {
            var created = Value<PlaylistDto>(await CreatePlaylist(
                new CreatePlaylistRequest("Road Trip", [1]),
                db, Accessor(Alex), Scope(Alex), OwnerLookup, new LibraryPlaylistExportQueue(), default));
            playlistId = created.Id;
            await AddCollaborator(
                playlistId, new AddPlaylistCollaboratorRequest(Maya.Id, "editor"),
                db, Accessor(Alex), Scope(Alex), default);
        }

        // Maya (Editor) sees the playlist, adds songs 2 & 3, and sees attribution
        await using (var db = Context(options, Maya))
        {
            var listed = Value<PlaylistsResponse>(await ListPlaylists(db, Accessor(Maya), Scope(Maya), OwnerLookup, default));
            var shared = Assert.Single(listed.Playlists);
            Assert.Equal("editor", shared.Role);
            Assert.Equal("Alex", shared.OwnerDisplayName);
            Assert.Equal("Alex", shared.TrackContributors![1].DisplayName);

            var added = Value<PlaylistSongsResult>(await AddSongs(
                playlistId, new PlaylistSongsRequest([2, 3]),
                db, Accessor(Maya), Scope(Maya), OwnerLookup, new LibraryPlaylistExportQueue(), default));
            Assert.Equal(2, added.Added);
            Assert.Equal([1, 2, 3], added.Playlist.SongIds);
            Assert.Equal("Alex", added.Playlist.TrackContributors![1].DisplayName);
            Assert.Equal("Maya", added.Playlist.TrackContributors![2].DisplayName);
            Assert.Equal("Maya", added.Playlist.TrackContributors![3].DisplayName);

            // Reorder songs
            var reordered = Value<PlaylistDto>(await ReorderSongs(
                playlistId, new PlaylistSongsRequest([3, 1, 2]),
                db, Accessor(Maya), Scope(Maya), OwnerLookup, new LibraryPlaylistExportQueue(), default));
            Assert.Equal([3, 1, 2], reordered.SongIds);

            // Remove song 1
            var removed = Value<PlaylistDto>(await RemoveSong(
                playlistId, 1, db, Accessor(Maya), Scope(Maya), OwnerLookup, new LibraryPlaylistExportQueue(), default));
            Assert.Equal([3, 2], removed.SongIds);
        }

        // Editor cannot perform owner-only operations (403 Forbidden)
        await using (var db = Context(options, Maya))
        {
            Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await UpdatePlaylist(
                playlistId, new UpdatePlaylistRequest("Hijacked", null),
                db, Accessor(Maya), Scope(Maya), OwnerLookup, new PlaylistsEndpointsTests.RecordingExporter(), new LibraryPlaylistExportQueue(), default)));
            Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await DeletePlaylist(
                playlistId, db, new PlaylistsEndpointsTests.RecordingExporter(), new PlaylistsEndpointsTests.RecordingCoverStore(), default, Accessor(Maya))));
            Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await DeletePlaylistCover(
                playlistId, db, Scope(Maya), new PlaylistsEndpointsTests.RecordingCoverStore(), default, Accessor(Maya))));
            Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await AddCollaborator(
                playlistId, new AddPlaylistCollaboratorRequest(Sam.Id, "viewer"),
                db, Accessor(Maya), Scope(Maya), default)));
            Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await UpdateCollaboratorRole(
                playlistId, Maya.Id, new UpdatePlaylistCollaboratorRoleRequest("viewer"),
                db, Accessor(Maya), Scope(Maya), default)));
            Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await RemoveCollaborator(
                playlistId, Maya.Id, db, Accessor(Maya), Scope(Maya), default)));
        }
    }

    [Fact]
    public async Task Viewer_receives_403_on_all_write_endpoints_and_non_collaborator_receives_404()
    {
        var options = NewOptions();
        await SeedUsersAsync(options, Alex, Maya, Sam);
        await SeedSongsAsync(options,
            TestSongs.New("/music/1.flac", "One", "Artist", owner: Alex.Id, id: 1),
            TestSongs.New("/music/2.flac", "Two", "Artist", owner: Alex.Id, id: 2));
        await SeedLibraryGrantAsync(options, Alex.Id, Maya.Id);
        await SeedLibraryGrantAsync(options, Alex.Id, Sam.Id);

        int playlistId;
        await using (var db = Context(options, Alex))
        {
            var created = Value<PlaylistDto>(await CreatePlaylist(
                new CreatePlaylistRequest("Shared Mix", [1]),
                db, Accessor(Alex), Scope(Alex), OwnerLookup, new LibraryPlaylistExportQueue(), default));
            playlistId = created.Id;
            await AddCollaborator(
                playlistId, new AddPlaylistCollaboratorRequest(Maya.Id, "viewer"),
                db, Accessor(Alex), Scope(Alex), default);
        }

        // Viewer (Maya) can read, but receives 403 on all writes
        await using (var db = Context(options, Maya))
        {
            var read = Value<PlaylistDto>(await GetPlaylist(playlistId, db, Scope(Maya), default));
            Assert.Equal("viewer", read.Role);
            Assert.Equal([1], read.SongIds);

            Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await AddSongs(
                playlistId, new PlaylistSongsRequest([2]),
                db, Accessor(Maya), Scope(Maya), OwnerLookup, new LibraryPlaylistExportQueue(), default)));
            Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await ReorderSongs(
                playlistId, new PlaylistSongsRequest([1]),
                db, Accessor(Maya), Scope(Maya), OwnerLookup, new LibraryPlaylistExportQueue(), default)));
            Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await RemoveSong(
                playlistId, 1, db, Accessor(Maya), Scope(Maya), OwnerLookup, new LibraryPlaylistExportQueue(), default)));
            Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await RemoveSongs(
                playlistId, new PlaylistSongsRequest([1]),
                db, Accessor(Maya), Scope(Maya), OwnerLookup, new LibraryPlaylistExportQueue(), default)));
            Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await UpdatePlaylist(
                playlistId, new UpdatePlaylistRequest("New Name", null),
                db, Accessor(Maya), Scope(Maya), OwnerLookup, new PlaylistsEndpointsTests.RecordingExporter(), new LibraryPlaylistExportQueue(), default)));
            Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await DeletePlaylist(
                playlistId, db, new PlaylistsEndpointsTests.RecordingExporter(), new PlaylistsEndpointsTests.RecordingCoverStore(), default, Accessor(Maya))));
        }

        // Non-collaborator (Sam) receives 404 on every read and write endpoint
        await using (var db = Context(options, Sam))
        {
            Assert.Equal(StatusCodes.Status404NotFound, StatusOf(await GetPlaylist(playlistId, db, Scope(Sam), default)));
            Assert.Equal(StatusCodes.Status404NotFound, StatusOf(await ListCollaborators(playlistId, db, Accessor(Sam), default)));
            Assert.Equal(StatusCodes.Status404NotFound, StatusOf(await AddSongs(
                playlistId, new PlaylistSongsRequest([2]),
                db, Accessor(Sam), Scope(Sam), OwnerLookup, new LibraryPlaylistExportQueue(), default)));
            Assert.Equal(StatusCodes.Status404NotFound, StatusOf(await UpdatePlaylist(
                playlistId, new UpdatePlaylistRequest("Nope", null),
                db, Accessor(Sam), Scope(Sam), OwnerLookup, new PlaylistsEndpointsTests.RecordingExporter(), new LibraryPlaylistExportQueue(), default)));
            Assert.Equal(StatusCodes.Status404NotFound, StatusOf(await DeletePlaylist(
                playlistId, db, new PlaylistsEndpointsTests.RecordingExporter(), new PlaylistsEndpointsTests.RecordingCoverStore(), default, Accessor(Sam))));
            Assert.Equal(StatusCodes.Status404NotFound, StatusOf(await LeavePlaylist(playlistId, db, Accessor(Sam), default)));
        }
    }

    [Fact]
    public async Task Collaborator_leaving_hides_playlist_while_keeping_added_tracks()
    {
        var options = NewOptions();
        await SeedUsersAsync(options, Alex, Maya);
        await SeedSongsAsync(options,
            TestSongs.New("/music/1.flac", "One", "Artist", owner: Alex.Id, id: 1),
            TestSongs.New("/music/2.flac", "Two", "Artist", owner: Alex.Id, id: 2));
        await SeedLibraryGrantAsync(options, Alex.Id, Maya.Id);

        int playlistId;
        await using (var db = Context(options, Alex))
        {
            var created = Value<PlaylistDto>(await CreatePlaylist(
                new CreatePlaylistRequest("Leave Test", [1]),
                db, Accessor(Alex), Scope(Alex), OwnerLookup, new LibraryPlaylistExportQueue(), default));
            playlistId = created.Id;
            await AddCollaborator(
                playlistId, new AddPlaylistCollaboratorRequest(Maya.Id, "editor"),
                db, Accessor(Alex), Scope(Alex), default);
        }

        // Maya adds track 2, then leaves
        await using (var db = Context(options, Maya))
        {
            await AddSongs(
                playlistId, new PlaylistSongsRequest([2]),
                db, Accessor(Maya), Scope(Maya), OwnerLookup, new LibraryPlaylistExportQueue(), default);
            var leaveResult = await LeavePlaylist(playlistId, db, Accessor(Maya), default);
            Assert.Equal(StatusCodes.Status200OK, StatusOf(leaveResult));
        }

        // Maya no longer sees the playlist
        await using (var db = Context(options, Maya))
        {
            var list = Value<PlaylistsResponse>(await ListPlaylists(db, Accessor(Maya), Scope(Maya), OwnerLookup, default));
            Assert.Empty(list.Playlists);
            Assert.Equal(StatusCodes.Status404NotFound, StatusOf(await GetPlaylist(playlistId, db, Scope(Maya), default)));
        }

        // Alex still has both tracks, including track 2 added by Maya
        await using (var db = Context(options, Alex))
        {
            var read = Value<PlaylistDto>(await GetPlaylist(playlistId, db, Scope(Alex), default));
            Assert.Equal([1, 2], read.SongIds);
            Assert.Equal("Maya", read.TrackContributors![2].DisplayName);
            Assert.Null(read.Collaborators);
        }
    }

    [Fact]
    public async Task Collaborator_only_sees_songs_within_their_own_library_scope()
    {
        var options = NewOptions();
        await SeedUsersAsync(options, Alex, Maya);
        // Song 1 is owned by Alex (no grant to Maya); Song 2 is owned by Maya
        await SeedSongsAsync(options,
            TestSongs.New("/music/1.flac", "Alex Only", "Artist", owner: Alex.Id, id: 1),
            TestSongs.New("/music/2.flac", "Maya Own", "Artist", owner: Maya.Id, id: 2));

        int playlistId;
        await using (var db = Context(options, Alex))
        {
            var created = Value<PlaylistDto>(await CreatePlaylist(
                new CreatePlaylistRequest("Scoped Mix", [1]),
                db, Accessor(Alex), Scope(Alex), OwnerLookup, new LibraryPlaylistExportQueue(), default));
            playlistId = created.Id;
            await AddCollaborator(
                playlistId, new AddPlaylistCollaboratorRequest(Maya.Id, "editor"),
                db, Accessor(Alex), Scope(Alex), default);
        }

        // Maya has no grant to Alex's library -> song 1 is invisible to Maya, but Maya can add song 2
        await using (var db = Context(options, Maya))
        {
            var before = Value<PlaylistDto>(await GetPlaylist(playlistId, db, Scope(Maya), default));
            Assert.Empty(before.SongIds);

            var added = Value<PlaylistSongsResult>(await AddSongs(
                playlistId, new PlaylistSongsRequest([2]),
                db, Accessor(Maya), Scope(Maya), OwnerLookup, new LibraryPlaylistExportQueue(), default));
            Assert.Equal(1, added.Added);
            Assert.Equal([2], added.Playlist.SongIds);
        }
    }

    [Fact]
    public async Task Smart_and_synced_playlists_reject_collaborators()
    {
        var options = NewOptions();
        await SeedUsersAsync(options, Alex, Maya);

        int smartId, syncedId;
        await using (var db = Context(options, Alex))
        {
            var smart = new Playlist
            {
                OwnerUserId = Alex.Id,
                Name = "Smart Mix",
                SmartRulesJson = "{\"root\":{\"match\":\"all\",\"rules\":[]}}",
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow,
            };
            var source = new WishlistSource
            {
                OwnerUserId = Alex.Id,
                Name = "Remote Spotify",
                SourceType = WishlistSourceType.Playlist,
                SpotifyPlaylistId = "sp-123",
                CreatedAtUtc = DateTime.UtcNow,
            };
            db.WishlistSources.Add(source);
            db.Playlists.Add(smart);
            await db.SaveChangesAsync();

            var synced = new Playlist
            {
                OwnerUserId = Alex.Id,
                Name = "Remote Spotify",
                WishlistSourceId = source.Id,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow,
            };
            db.Playlists.Add(synced);
            await db.SaveChangesAsync();

            smartId = smart.Id;
            syncedId = synced.Id;
        }

        await using (var db = Context(options, Alex))
        {
            Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(await AddCollaborator(
                smartId, new AddPlaylistCollaboratorRequest(Maya.Id, "editor"),
                db, Accessor(Alex), Scope(Alex), default)));
            Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(await AddCollaborator(
                syncedId, new AddPlaylistCollaboratorRequest(Maya.Id, "editor"),
                db, Accessor(Alex), Scope(Alex), default)));
        }
    }

    [Fact]
    public async Task A_member_can_only_find_and_invite_people_they_already_know()
    {
        var options = NewOptions();
        await SeedUsersAsync(options, Alex, Maya, Sam, Jordan);
        await SeedLibraryGrantAsync(options, Maya.Id, Jordan.Id);

        await using var db = Context(options, Maya);
        var playlist = Value<PlaylistDto>(await CreatePlaylist(
            new CreatePlaylistRequest("Mine", []),
            db, Accessor(Maya), Scope(Maya), OwnerLookup, new LibraryPlaylistExportQueue(), default));

        // The admin and the person she shares her library with, but not Sam.
        var listed = Value<PlaylistCollaboratorsResponse>(await ListCollaborators(playlist.Id, db, Accessor(Maya), default));
        Assert.Equal(["Alex", "Jordan"], listed.EligibleUsers.Select(u => u.DisplayName).ToList());

        // Sam answers exactly like an account that does not exist, however they are named.
        foreach (var request in new[]
        {
            new AddPlaylistCollaboratorRequest(Sam.Id, "viewer"),
            new AddPlaylistCollaboratorRequest(null, "viewer", Sam.Email),
            new AddPlaylistCollaboratorRequest(null, "viewer", Sam.DisplayName),
            new AddPlaylistCollaboratorRequest(null, "viewer", "nobody@test.local"),
        })
        {
            Assert.Equal(StatusCodes.Status404NotFound, StatusOf(await AddCollaborator(
                playlist.Id, request, db, Accessor(Maya), Scope(Maya), default)));
        }

        var invited = Value<PlaylistDto>(await AddCollaborator(
            playlist.Id, new AddPlaylistCollaboratorRequest(null, "viewer", Jordan.Email),
            db, Accessor(Maya), Scope(Maya), default));
        Assert.Equal("Jordan", Assert.Single(invited.Collaborators!).DisplayName);
    }

    [Fact]
    public async Task A_collaborator_cannot_publish_the_owners_playlist_as_a_share_link()
    {
        var options = NewOptions();
        await SeedUsersAsync(options, Alex, Maya);

        int playlistId;
        await using (var db = Context(options, Alex))
        {
            playlistId = Value<PlaylistDto>(await CreatePlaylist(
                new CreatePlaylistRequest("Private", []),
                db, Accessor(Alex), Scope(Alex), OwnerLookup, new LibraryPlaylistExportQueue(), default)).Id;
            await AddCollaborator(
                playlistId, new AddPlaylistCollaboratorRequest(Maya.Id, "editor"),
                db, Accessor(Alex), Scope(Alex), default);
        }

        await using (var db = Context(options, Maya))
        {
            Assert.Equal(StatusCodes.Status200OK, StatusOf(await GetPlaylist(playlistId, db, Scope(Maya), default)));
            Assert.Equal(StatusCodes.Status404NotFound, StatusOf(await SharesEndpoints.CreateShare(
                new SharesEndpoints.CreateShareRequest(null, "playlist", PlaylistId: playlistId), db, Accessor(Maya), default)));
            Assert.Empty(await db.SongShares.IgnoreQueryFilters().ToListAsync());
        }

        await using (var db = Context(options, Alex))
            Assert.Equal(StatusCodes.Status200OK, StatusOf(await SharesEndpoints.CreateShare(
                new SharesEndpoints.CreateShareRequest(null, "playlist", PlaylistId: playlistId), db, Accessor(Alex), default)));
    }

    private static DbContextOptions<MusicHoarderDbContext> NewOptions() =>
        new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

    private static MusicHoarderDbContext Context(DbContextOptions<MusicHoarderDbContext> options, CurrentUser user) =>
        new(options, Accessor(user));

    private static TestCurrentUserAccessor Accessor(CurrentUser user) => new(user);

    private static ILibraryScopeResolver Scope(CurrentUser user) => TestLibraryScope.For(user);

    private static async Task SeedUsersAsync(DbContextOptions<MusicHoarderDbContext> options, params CurrentUser[] users)
    {
        await using var db = new MusicHoarderDbContext(options);
        foreach (var u in users)
        {
            db.Users.Add(new User
            {
                Id = u.Id,
                Email = u.Email,
                EmailNormalized = User.Normalize(u.Email),
                DisplayName = u.DisplayName,
                Role = u.Role,
                Capabilities = u.Capabilities,
                CreatedAtUtc = DateTime.UtcNow,
            });
        }
        await db.SaveChangesAsync();
    }

    private static async Task SeedSongsAsync(DbContextOptions<MusicHoarderDbContext> options, params SongMetadata[] songs)
    {
        await using var db = new MusicHoarderDbContext(options);
        foreach (var song in songs)
            song.LibraryBuildStatus = LibraryBuildStatus.Done;
        db.Songs.AddRange(songs);
        await db.SaveChangesAsync();
    }

    private static async Task SeedLibraryGrantAsync(DbContextOptions<MusicHoarderDbContext> options, Guid ownerId, Guid granteeId)
    {
        await using var db = new MusicHoarderDbContext(options);
        db.LibraryShareGrants.Add(new LibraryShareGrant
        {
            OwnerUserId = ownerId,
            GranteeUserId = granteeId,
            Scope = ShareGrantScope.Library,
            CreatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static T Value<T>(IResult result) => Assert.IsType<T>(((IValueHttpResult)result).Value);

    private static int StatusOf(IResult result) => ((IStatusCodeHttpResult)result).StatusCode ?? 0;

    private sealed class FixedOwnerLookup(Guid ownerId) : IOwnerLookupService
    {
        public Guid OwnerUserId => ownerId;
    }
}
