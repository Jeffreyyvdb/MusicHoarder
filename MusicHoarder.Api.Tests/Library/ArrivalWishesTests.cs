using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Deezer;
using MusicHoarder.Api.Tests.Persistence;
using MusicHoarder.Api.Tests.Sharing;

namespace MusicHoarder.Api.Tests.Library;

/// <summary>Liking a song, or putting it on a playlist, before the library has it.</summary>
public sealed class ArrivalWishesTests : IAsyncLifetime
{
    private const string DeezerId = "3135556";
    private static readonly Guid Owner = WellKnownUsers.OwnerId;

    private readonly RecordingNavidromeEnqueuer _navidrome = new();
    private PostgresTestDatabase _pg = null!;
    private int _files;

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(PostgresTestDatabase.ServerConnectionString)) return;
        _pg = await PostgresTestDatabase.CreateAsync();
        await using var db = _pg.NewContext();
        db.Users.Add(new User { Id = TestUsers.FriendId, Email = "a@example.test", EmailNormalized = "A@EXAMPLE.TEST" });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        if (_pg is not null) await _pg.DisposeAsync();
    }

    [PostgresFact]
    public async Task A_like_and_a_playlist_wait_for_the_song_and_are_given_to_it_once()
    {
        var had = await AddSongAsync(Owner);
        var playlist = await AddPlaylistAsync(Owner, had);
        Assert.Equal(StatusCodes.Status202Accepted, await ImportAsync(like: true, playlist));
        Assert.Equal(StatusCodes.Status202Accepted, await ImportAsync(like: true, playlist));
        await GrantAsync();
        Assert.Equal([had], await EntriesAsync(playlist));

        var arrived = await AddSongAsync(Owner);
        await LinkAsync(arrived);
        await GrantAsync();
        await GrantAsync();

        await using var db = _pg.NewContext();
        Assert.NotNull((await db.Songs.SingleAsync(s => s.Id == arrived)).LikedAtUtc);
        Assert.Equal([had, arrived], await EntriesAsync(playlist));
        Assert.Null((await db.WishlistItems.SingleAsync()).LikeOnArrivalAtUtc);
        Assert.Empty(await db.WishlistItemPlaylists.ToListAsync());
        Assert.Equal([(arrived, Owner)], _navidrome.Calls);
    }

    [PostgresFact]
    public async Task Someone_who_may_not_like_songs_cannot_have_one_liked_on_arrival()
    {
        var downloader = new CurrentUser(TestUsers.FriendId, "a@example.test", UserRole.Member, "A", Capability.DownloadMusic);

        Assert.Equal(StatusCodes.Status403Forbidden, await ImportAsync(like: true, playlist: null, caller: downloader));

        await using var db = _pg.NewContext();
        Assert.Empty(await db.WishlistItems.ToListAsync());
    }

    [PostgresFact]
    public async Task A_shared_playlist_takes_the_song_from_an_editor_and_from_nobody_else()
    {
        var shared = await AddPlaylistAsync(TestUsers.FriendId);
        await ShareAsync(shared, PlaylistCollaboratorRole.Viewer);
        Assert.Equal(StatusCodes.Status403Forbidden, await ImportAsync(like: false, shared, asOwner: true));

        await ShareAsync(shared, PlaylistCollaboratorRole.Editor);
        Assert.Equal(StatusCodes.Status202Accepted, await ImportAsync(like: false, shared, asOwner: true));
        var arrived = await AddSongAsync(Owner);
        await LinkAsync(arrived);
        await GrantAsync();

        await using var db = _pg.NewContext();
        var entry = await db.PlaylistEntries.SingleAsync(e => e.PlaylistId == shared);
        Assert.Equal((arrived, (Guid?)Owner), (entry.SongId, entry.AddedByUserId));
    }

    [PostgresFact]
    public async Task A_playlist_no_longer_shared_does_not_take_the_song()
    {
        var shared = await AddPlaylistAsync(TestUsers.FriendId);
        await ShareAsync(shared, PlaylistCollaboratorRole.Editor);
        await ImportAsync(like: false, shared, asOwner: true);
        await ShareAsync(shared, null);
        await LinkAsync(await AddSongAsync(Owner));

        await GrantAsync();

        Assert.Empty(await EntriesAsync(shared));
    }

    [PostgresFact]
    public async Task Liking_a_song_that_already_arrived_likes_it_at_once_and_downloads_nothing()
    {
        await ImportAsync(like: false, playlist: null);
        var arrived = await AddSongAsync(Owner);
        await LinkAsync(arrived);

        Assert.Equal(StatusCodes.Status200OK, await ImportAsync(like: true, playlist: null));

        await using var db = _pg.NewContext();
        Assert.NotNull((await db.Songs.SingleAsync(s => s.Id == arrived)).LikedAtUtc);
        Assert.Equal(WishlistItemStatus.Downloaded, (await db.WishlistItems.SingleAsync()).Status);
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Liking_a_song_that_was_removed_from_the_library_fetches_it_again(bool linkCleared)
    {
        await ImportAsync(like: false, playlist: null);
        var removed = await AddSongAsync(Owner);
        await LinkAsync(removed);
        await using (var db = _pg.NewContext())
        {
            var song = await db.Songs.SingleAsync(s => s.Id == removed);
            song.SoftDelete();
            var item = await db.WishlistItems.SingleAsync();
            item.DownloadedFilePath = song.SourcePath;
            // The worker's next pass takes the link off.
            if (linkCleared) item.DownloadedSongId = null;
            await db.SaveChangesAsync();
        }

        Assert.Equal(StatusCodes.Status202Accepted, await ImportAsync(like: true, playlist: null));

        await using var after = _pg.NewContext();
        var asked = await after.WishlistItems.SingleAsync();
        Assert.Equal(WishlistItemStatus.Pending, asked.Status);
        Assert.NotNull(asked.LikeOnArrivalAtUtc);
    }

    [PostgresFact]
    public async Task Liking_a_removed_song_that_another_import_brought_fetches_it_again()
    {
        var removed = await AddSongAsync(Owner);
        await using (var db = _pg.NewContext())
        {
            var song = await db.Songs.SingleAsync(s => s.Id == removed);
            song.SoftDelete();
            db.WishlistItems.Add(new WishlistItem
            {
                OwnerUserId = Owner, SpotifyTrackId = "spotify", Isrc = "GBDUW0000059", Title = "Song", Artist = "Artist",
                Status = WishlistItemStatus.Downloaded, DownloadedFilePath = song.SourcePath,
                CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal(StatusCodes.Status202Accepted, await ImportAsync(like: true, playlist: null));

        await using var after = _pg.NewContext();
        var asked = await after.WishlistItems.SingleAsync();
        Assert.Equal((WishlistItemStatus.Pending, DeezerId), (asked.Status, asked.DeezerTrackId));
    }

    [PostgresTheory]
    [InlineData(Capability.DownloadMusic, false)]
    [InlineData(Capability.DownloadMusic | Capability.TrackListening, true)]
    public async Task A_like_arrives_only_for_somebody_who_may_still_like_songs(Capability now, bool liked)
    {
        var arrived = await AddSongAsync(TestUsers.FriendId);
        var playlist = await AddPlaylistAsync(TestUsers.FriendId);
        await using (var db = _pg.NewContext())
        {
            await db.Users.Where(u => u.Id == TestUsers.FriendId).ExecuteUpdateAsync(u => u
                .SetProperty(x => x.Role, UserRole.Member).SetProperty(x => x.Capabilities, now));
            var item = new WishlistItem
            {
                OwnerUserId = TestUsers.FriendId, Title = "Song", Artist = "Artist", Status = WishlistItemStatus.Downloaded,
                DownloadedSongId = arrived, LikeOnArrivalAtUtc = DateTime.UtcNow, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
            };
            db.WishlistItems.Add(item);
            await db.SaveChangesAsync();
            db.WishlistItemPlaylists.Add(new WishlistItemPlaylist { WishlistItemId = item.Id, PlaylistId = playlist, AddedAtUtc = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        await GrantAsync();

        await using var after = _pg.NewContext();
        Assert.Equal(liked, (await after.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == arrived)).LikedAtUtc is not null);
        Assert.Null((await after.WishlistItems.IgnoreQueryFilters().SingleAsync()).LikeOnArrivalAtUtc);
        Assert.Equal([arrived], await after.PlaylistEntries.IgnoreQueryFilters().Where(e => e.PlaylistId == playlist).Select(e => e.SongId).ToArrayAsync());
    }

    [PostgresFact]
    public async Task An_arrival_waits_for_the_deletion_of_its_account_before_it_locks_the_song()
    {
        await ImportAsync(like: true, playlist: null);
        var arrived = await AddSongAsync(Owner);
        await LinkAsync(arrived);

        await using var deleting = _pg.NewContext();
        await using var tx = await deleting.Database.BeginTransactionAsync();
        await deleting.Database.ExecuteSqlAsync($"SELECT 1 FROM \"Users\" WHERE \"Id\" = {Owner} FOR UPDATE");
        var grant = GrantAsync();
        await using (var watching = _pg.NewContext())
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (await watching.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'").SingleAsync() == 0)
            {
                Assert.True(DateTime.UtcNow < deadline, "The arrival never waited.");
                await Task.Delay(20);
            }
        }

        // Throws when the arrival holds the song.
        await deleting.Database.ExecuteSqlAsync($"SELECT 1 FROM \"Songs\" WHERE \"Id\" = {arrived} FOR UPDATE NOWAIT");
        await tx.CommitAsync();
        await grant;

        await using var after = _pg.NewContext();
        Assert.NotNull((await after.Songs.SingleAsync(s => s.Id == arrived)).LikedAtUtc);
    }

    [PostgresFact]
    public async Task Liking_a_song_that_was_downloaded_but_is_not_listed_yet_waits_for_it()
    {
        await ImportAsync(like: false, playlist: null);
        await using (var db = _pg.NewContext())
            await db.WishlistItems.ExecuteUpdateAsync(u => u
                .SetProperty(w => w.Status, WishlistItemStatus.Downloaded).SetProperty(w => w.DownloadedFilePath, "/downloads/new.flac"));

        Assert.Equal(StatusCodes.Status200OK, await ImportAsync(like: true, playlist: null));
    }

    [PostgresFact]
    public async Task Taking_back_a_like_names_the_song_that_got_it_not_its_hidden_copy()
    {
        await ImportAsync(like: true, playlist: null);
        var shown = await AddSongAsync(Owner);
        await LinkAsync(await AddSongAsync(Owner, duplicateOf: shown));
        await GrantAsync();

        await using var db = _pg.NewContext();
        var result = await ImportEndpoints.WithdrawLike((await db.WishlistItems.SingleAsync()).Id, db, default);

        Assert.Equal(shown, Assert.IsAssignableFrom<IValueHttpResult>(result).Value?.GetType().GetProperty("songId")?.GetValue(((IValueHttpResult)result).Value));
    }

    [PostgresFact]
    public async Task A_like_taken_back_before_the_song_arrives_does_not_come_with_it()
    {
        await ImportAsync(like: true, playlist: null);
        await using (var db = _pg.NewContext())
            await ImportEndpoints.WithdrawLike((await db.WishlistItems.SingleAsync()).Id, db, default);

        var arrived = await AddSongAsync(Owner);
        await LinkAsync(arrived);
        await GrantAsync();

        await using var after = _pg.NewContext();
        Assert.Null((await after.Songs.SingleAsync(s => s.Id == arrived)).LikedAtUtc);
        Assert.Empty(_navidrome.Calls);
    }

    [PostgresFact]
    public async Task A_song_that_is_a_copy_of_one_the_library_shows_gives_the_like_to_that_one()
    {
        await ImportAsync(like: true, playlist: null);
        var shown = await AddSongAsync(Owner);
        var copy = await AddSongAsync(Owner, duplicateOf: shown);
        await LinkAsync(copy);
        await GrantAsync();

        await using var db = _pg.NewContext();
        Assert.NotNull((await db.Songs.SingleAsync(s => s.Id == shown)).LikedAtUtc);
        Assert.Null((await db.Songs.SingleAsync(s => s.Id == copy)).LikedAtUtc);
    }

    [PostgresFact]
    public async Task A_playlist_that_is_gone_or_somebody_elses_is_refused_before_anything_is_queued()
    {
        var theirs = await AddPlaylistAsync(TestUsers.FriendId);

        Assert.Equal(StatusCodes.Status404NotFound, await ImportAsync(like: false, playlist: 9999));
        Assert.Equal(StatusCodes.Status404NotFound, await ImportAsync(like: false, playlist: theirs, asOwner: true));

        await using var db = _pg.NewContext();
        Assert.Empty(await db.WishlistItems.ToListAsync());
    }

    [PostgresFact]
    public async Task Deleting_the_playlist_drops_the_wish_and_the_like_still_arrives()
    {
        var playlist = await AddPlaylistAsync(Owner);
        await ImportAsync(like: true, playlist);
        await using (var db = _pg.NewContext())
            await db.Playlists.Where(p => p.Id == playlist).ExecuteDeleteAsync();

        var arrived = await AddSongAsync(Owner);
        await LinkAsync(arrived);
        await GrantAsync();

        await using var after = _pg.NewContext();
        Assert.NotNull((await after.Songs.SingleAsync(s => s.Id == arrived)).LikedAtUtc);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private ArrivalWishes Wishes(MusicHoarderDbContext db) =>
        new(db, _navidrome, new RecordingTrackSyncEnqueuer(), new RecordingSpotifyLikeTrigger(),
            new LibraryPlaylistExportQueue(), NullLogger<ArrivalWishes>.Instance);

    private async Task GrantAsync()
    {
        await using var db = _pg.NewContext();
        await Wishes(db).GrantArrivedAsync(default);
    }

    private async Task<int?> ImportAsync(bool like, int? playlist, bool asOwner = false, CurrentUser? caller = null)
    {
        var deezer = new FakeDeezerCatalogService();
        deezer.TracksById[DeezerId] = new DeezerCatalogTrack(DeezerId, "Song", "Artist", "Album", 2001, 4, 224_000, "GBDUW0000059");
        var user = new TestCurrentUserAccessor(caller ?? TestCurrentUserAccessor.OwnerUser);
        await using var db = asOwner ? _pg.NewContextFor(user.User!) : _pg.NewContext();
        var body = new ImportTrackRequest(null, null, null, null, null, null, null, null, null,
            DeezerTrackId: DeezerId, Like: like, PlaylistId: playlist);
        var result = await ImportEndpoints.ImportTrack(body, db, user, new JobManager(), deezer,
            new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions { EnableWishlistDownloads = true, DownloadDirectory = "/downloads" }),
            default, wishes: Wishes(db));
        return Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode;
    }

    private async Task<int> AddSongAsync(Guid owner, int? duplicateOf = null)
    {
        await using var db = _pg.NewContext();
        var name = $"{++_files}.flac";
        var song = new SongMetadata
        {
            OwnerUserId = owner, SourcePath = $"/downloads/{name}", FileName = name, Extension = ".flac",
            Title = "Song", Artist = "Artist", FileSizeBytes = 1, LastModifiedUtc = DateTime.UtcNow, IndexedAtUtc = DateTime.UtcNow,
            IsDuplicate = duplicateOf is not null, DuplicateOfId = duplicateOf,
        };
        db.Songs.Add(song);
        await db.SaveChangesAsync();
        return song.Id;
    }

    private async Task LinkAsync(int songId)
    {
        await using var db = _pg.NewContext();
        await db.WishlistItems.ExecuteUpdateAsync(u => u
            .SetProperty(w => w.Status, WishlistItemStatus.Downloaded).SetProperty(w => w.DownloadedSongId, songId));
    }

    private async Task<int> AddPlaylistAsync(Guid owner, params int[] songs)
    {
        await using var db = _pg.NewContext();
        var playlist = new Playlist { OwnerUserId = owner, Name = "Mine" };
        playlist.Entries.AddRange(songs.Select((id, i) => new PlaylistEntry { SongId = id, Position = i }));
        db.Playlists.Add(playlist);
        await db.SaveChangesAsync();
        return playlist.Id;
    }

    private async Task ShareAsync(int playlistId, PlaylistCollaboratorRole? role)
    {
        await using var db = _pg.NewContext();
        await db.PlaylistCollaborators.Where(c => c.PlaylistId == playlistId).ExecuteDeleteAsync();
        if (role is not { } given) return;
        db.PlaylistCollaborators.Add(new PlaylistCollaborator
        {
            PlaylistId = playlistId, UserId = Owner, Role = given, InvitedByUserId = TestUsers.FriendId, AddedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private async Task<int[]> EntriesAsync(int playlistId)
    {
        await using var db = _pg.NewContext();
        return await db.PlaylistEntries.Where(e => e.PlaylistId == playlistId).OrderBy(e => e.Position).Select(e => e.SongId).ToArrayAsync();
    }
}
