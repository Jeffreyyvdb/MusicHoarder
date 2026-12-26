using System.IO.Abstractions.TestingHelpers;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Enrichment;
using MusicHoarder.Api.Tests.Persistence;
using MusicHoarder.Api.Tests.Sharing;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Tests.Library;

/// <summary>What the song that replaces a reported one takes over from it, from the report to the arrival.</summary>
public sealed class ReplacedSongStateTests : IAsyncLifetime
{
    private static readonly Guid Member = TestUsers.FriendId;
    private static readonly Guid OtherMember = TestUsers.SecondFriendId;
    private static readonly DateTime Liked = new(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Played = new(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);

    private readonly RecordingNavidromeEnqueuer _navidrome = new();
    private readonly RecordingSpotifyLikeTrigger _spotify = new();
    private readonly SpotifyLikeSweepGate _sweep = new();
    private PostgresTestDatabase _pg = null!;
    private int _files;

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(PostgresTestDatabase.ServerConnectionString)) return;
        _pg = await PostgresTestDatabase.CreateAsync();
        await using var db = _pg.NewContext();
        foreach (var (id, name) in new[] { (Member, "a"), (OtherMember, "b") })
            db.Users.Add(new User { Id = id, Email = $"{name}@example.test", EmailNormalized = $"{name}@example.test".ToUpperInvariant() });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        if (_pg is not null) await _pg.DisposeAsync();
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_replacement_takes_over_the_like_the_plays_and_the_playlist_places(bool libraryOwner)
    {
        var owner = libraryOwner ? WellKnownUsers.OwnerId : Member;
        var (old, request) = await AddDownloadedAsync(owner);
        var (first, last) = (await AddSongAsync(owner), await AddSongAsync(owner));
        var playlist = await AddPlaylistAsync(owner, first, old, last);
        await UseAsync(owner, old, plays: 3);

        await ReplaceAsync(owner, old);
        await MoveAsync();
        Assert.Equal((Liked, 3), Heart(await SongAsync(old)));

        var arrived = await ArriveAsync(request);
        await MoveAsync();
        await MoveAsync();

        Assert.Equal((Liked, 3), Heart(await SongAsync(arrived)));
        Assert.Equal(Played, (await SongAsync(arrived)).LastPlayedAtUtc);
        Assert.Equal((null, 0), Heart(await SongAsync(old)));
        Assert.Equal([first, arrived, last], await EntriesAsync(playlist));
        await using var db = _pg.NewContext();
        Assert.All(await db.ListeningEvents.ToListAsync(), e => Assert.Equal((arrived, "Heard as"), (e.SongId, e.Title)));
        Assert.Equal(3, await db.ListeningEvents.CountAsync());
        Assert.Equal(arrived, (await db.SongSkips.SingleAsync()).SongId);
        Assert.Empty(await db.ScrobbleOutboxItems.ToListAsync());
        Assert.Null((await db.WishlistItems.SingleAsync(w => w.Id == request)).ReplacesSongId);
        Assert.Equal([(arrived, owner)], _navidrome.Calls);
    }

    [PostgresFact]
    public async Task A_song_the_person_already_had_adds_the_two_together_without_a_second_playlist_entry()
    {
        var (old, request) = await AddDownloadedAsync(Member);
        var had = await AddSongAsync(Member);
        var playlist = await AddPlaylistAsync(Member, had, old);
        await UseAsync(Member, old, plays: 2);
        await using (var db = _pg.NewContext())
        {
            var song = await db.Songs.SingleAsync(s => s.Id == had);
            (song.LikedAtUtc, song.PlayCount, song.LastPlayedAtUtc) = (Liked.AddMonths(2), 5, Played.AddDays(3));
            await db.SaveChangesAsync();
        }

        await ReplaceAsync(Member, old);
        await LinkAsync(request, had, WishlistItemStatus.SkippedOwned);
        await MoveAsync();
        await MoveAsync();

        var kept = await SongAsync(had);
        Assert.Equal((Liked, 7), Heart(kept));
        Assert.Equal(Played.AddDays(3), kept.LastPlayedAtUtc);
        Assert.Equal([had], await EntriesAsync(playlist));
        Assert.Empty(_navidrome.Calls);
    }

    [PostgresFact]
    public async Task A_duplicate_gives_the_state_to_the_song_that_stands_for_it()
    {
        var (old, request) = await AddDownloadedAsync(Member);
        var keeper = await AddSongAsync(Member);
        await UseAsync(Member, old, plays: 1);
        await ReplaceAsync(Member, old);
        var arrived = await ArriveAsync(request);
        await using (var db = _pg.NewContext())
            await db.Songs.Where(s => s.Id == arrived).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.IsDuplicate, true).SetProperty(s => s.DuplicateOfId, keeper));

        await MoveAsync();

        Assert.Equal((Liked, 1), Heart(await SongAsync(keeper)));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_replacement_that_is_reported_too_passes_everything_on(bool movedInBetween)
    {
        var (old, request) = await AddDownloadedAsync(Member);
        var playlist = await AddPlaylistAsync(Member, old);
        await UseAsync(Member, old, plays: 2);
        await ReplaceAsync(Member, old);
        var second = await ArriveAsync(request);
        if (movedInBetween) await MoveAsync();

        await ReplaceAsync(Member, second);
        var third = await ArriveAsync(request);
        await MoveAsync();

        Assert.Equal((Liked, 2), Heart(await SongAsync(third)));
        Assert.Equal([third], await EntriesAsync(playlist));
    }

    /// <summary>The request that fetched the song finds nothing more, and another one for the track does.</summary>
    [PostgresFact]
    public async Task Another_request_for_the_track_brings_the_state_back_after_a_second_report()
    {
        var (old, request) = await AddDownloadedAsync(Member);
        var other = await AddRequestAsync(Member, old, WishlistItemStatus.SkippedOwned);
        await UseAsync(Member, old, plays: 2);
        await ReplaceAsync(Member, old);
        var second = await ArriveAsync(request);
        await MoveAsync();
        await ReplaceAsync(Member, second);

        var third = await ArriveAsync(other);
        await MoveAsync();

        Assert.Equal((Liked, 2), Heart(await SongAsync(third)));
    }

    [PostgresFact]
    public async Task A_second_copy_takes_nothing_from_a_replacement_that_stays()
    {
        var (old, request) = await AddDownloadedAsync(Member);
        var other = await AddRequestAsync(Member, old, WishlistItemStatus.SkippedOwned);
        await UseAsync(Member, old, plays: 2);
        await ReplaceAsync(Member, old);
        var arrived = await ArriveAsync(request);
        await MoveAsync();

        var copy = await ArriveAsync(other);
        await MoveAsync();

        Assert.Equal((Liked, 2), Heart(await SongAsync(arrived)));
        Assert.Equal((null, 0), Heart(await SongAsync(copy)));
    }

    [PostgresFact]
    public async Task A_song_removed_without_a_replacement_gives_nothing_to_a_later_download()
    {
        var (old, request) = await AddDownloadedAsync(Member);
        await UseAsync(Member, old, plays: 2);
        await using (var db = _pg.NewContext())
            await Reports(db).ReportAsync(Member, old, SongReportReason.WrongSong, null, remove: true, default);

        await using (var db = _pg.NewContextFor(TestCurrentUserAccessor.FriendUser))
            Assert.Equal(StatusCodes.Status404NotFound, await UnlikeAsync(db, old));

        var arrived = await ArriveAsync(request);
        await MoveAsync();

        Assert.Equal((null, 0), Heart(await SongAsync(arrived)));
        Assert.Equal((Liked, 2), Heart(await SongAsync(old)));
    }

    [PostgresFact]
    public async Task What_is_undone_while_the_replacement_is_on_its_way_stays_undone()
    {
        var (old, request) = await AddDownloadedAsync(Member);
        var playlist = await AddPlaylistAsync(Member, old);
        await UseAsync(Member, old, plays: 1);
        await ReplaceAsync(Member, old);

        await using (var db = _pg.NewContextFor(TestCurrentUserAccessor.FriendUser))
        {
            Assert.Equal(StatusCodes.Status200OK, await UnlikeAsync(db, old));
            await db.PlaylistEntries.Where(e => e.SongId == old).ExecuteDeleteAsync();
        }
        var arrived = await ArriveAsync(request);
        await MoveAsync();

        Assert.Equal((null, 1), Heart(await SongAsync(arrived)));
        Assert.Empty(await EntriesAsync(playlist));
    }

    [PostgresFact]
    public async Task Nobody_else_loses_or_gains_anything()
    {
        var (old, request) = await AddDownloadedAsync(WellKnownUsers.OwnerId);
        var theirs = await AddPlaylistAsync(Member, old);
        await using (var db = _pg.NewContext())
        {
            db.UserSongStates.Add(new UserSongState { UserId = Member, SongId = old, LikedAtUtc = Liked, PlayCount = 4 });
            db.ListeningEvents.Add(Play(Member, old));
            await db.SaveChangesAsync();
        }

        await ReplaceAsync(WellKnownUsers.OwnerId, old);
        var arrived = await ArriveAsync(request);
        await MoveAsync();

        await using var check = _pg.NewContext();
        var state = await check.UserSongStates.SingleAsync();
        Assert.Equal((old, Liked, 4), (state.SongId, state.LikedAtUtc, state.PlayCount));
        Assert.Equal(old, (await check.ListeningEvents.SingleAsync()).SongId);
        Assert.Equal([old], await EntriesAsync(theirs));
        Assert.Equal((null, 0), Heart(await SongAsync(arrived)));
    }

    /// <summary>The new song counts as saved already, so nothing is saved twice, and an unlike finds the track.</summary>
    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_spotify_holds_for_the_old_song_moves_along(bool targetHasARow)
    {
        var owner = WellKnownUsers.OwnerId;
        var (old, request) = await AddDownloadedAsync(owner);
        await UseAsync(owner, old, plays: 0);
        await ReplaceAsync(owner, old);
        var arrived = await ArriveAsync(request);
        await using (var db = _pg.NewContext())
        {
            db.SpotifyLikeMirrors.Add(Mirror(old, liked: true));
            if (targetHasARow) db.SpotifyLikeMirrors.Add(Mirror(arrived, liked: false));
            await db.SaveChangesAsync();
        }

        await MoveAsync();

        await using var check = _pg.NewContext();
        var row = await check.SpotifyLikeMirrors.SingleAsync();
        Assert.Equal((arrived, true, $"track-{old}"), (row.SongId, row.LastSyncedLiked, row.SpotifyTrackId));

        SpotifyLikeMirror Mirror(int songId, bool liked)
        {
            var mirror = new SpotifyLikeMirror { OwnerUserId = owner, SongId = songId };
            mirror.Agree("account", $"track-{songId}", liked, Liked);
            return mirror;
        }
    }

    [PostgresFact]
    public async Task A_deleted_account_gets_nothing_back()
    {
        var (old, request) = await AddDownloadedAsync(Member);
        await UseAsync(Member, old, plays: 2);
        await ReplaceAsync(Member, old);
        var arrived = await ArriveAsync(request);
        await using (var db = _pg.NewContext())
        {
            await db.Songs.Where(s => s.Id == arrived).ExecuteUpdateAsync(u => u.SetProperty(s => s.DeletedAtUtc, Played));
            await db.Users.Where(u => u.Id == Member).ExecuteUpdateAsync(u => u.SetProperty(x => x.DeletedAtUtc, Played));
        }

        await MoveAsync();

        Assert.Equal((null, 0), Heart(await SongAsync(arrived)));
    }

    /// <summary>
    /// No pass had moved the first song's state yet, or even linked the request, and the second has gathered
    /// some of its own.
    /// </summary>
    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_replacement_reported_before_anything_moved_adds_its_own_state(bool linked)
    {
        var (old, request) = await AddDownloadedAsync(Member);
        await UseAsync(Member, old, plays: 2);
        await ReplaceAsync(Member, old);
        var second = await AddSongAsync(Member);
        await UseAsync(Member, second, plays: 1);
        var playlist = await AddPlaylistAsync(Member, second);
        await using (var db = _pg.NewContext())
        {
            var item = await db.WishlistItems.SingleAsync(w => w.Id == request);
            (item.Status, item.DownloadedFilePath) = (WishlistItemStatus.Downloaded, (await SongAsync(second)).SourcePath);
            item.DownloadedSongId = linked ? second : null;
            await db.SaveChangesAsync();
        }

        await ReplaceAsync(Member, second);
        var third = await ArriveAsync(request);
        await MoveAsync();

        Assert.Equal((Liked, 3), Heart(await SongAsync(third)));
        Assert.Equal([third], await EntriesAsync(playlist));
    }

    [PostgresFact]
    public async Task A_like_waits_for_a_spotify_sweep_that_is_running()
    {
        var (old, request) = await AddDownloadedAsync(WellKnownUsers.OwnerId);
        await UseAsync(WellKnownUsers.OwnerId, old, plays: 1);
        await ReplaceAsync(WellKnownUsers.OwnerId, old);
        var arrived = await ArriveAsync(request);

        using (await _sweep.EnterAsync(default))
            await MoveAsync();
        Assert.Equal((Liked, 1), Heart(await SongAsync(old)));

        await MoveAsync();
        Assert.Equal((Liked, 1), Heart(await SongAsync(arrived)));
    }

    [PostgresFact]
    public async Task A_replacement_asked_for_before_the_upgrade_still_gets_the_state()
    {
        var (old, request) = await AddDownloadedAsync(Member);
        await UseAsync(Member, old, plays: 2);
        await ReplaceAsync(Member, old);
        var (removed, parked) = await AddDownloadedAsync(Member);
        await using (var db = _pg.NewContext())
        {
            await Reports(db).ReportAsync(Member, removed, SongReportReason.WrongSong, null, remove: true, default);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261224184412_StopUsingDeletedAccountSessions");
            await migrator.MigrateAsync();
        }

        await using (var db = _pg.NewContext())
            Assert.Null((await db.WishlistItems.SingleAsync(w => w.Id == parked)).ReplacesSongId);
        var arrived = await ArriveAsync(request);
        await MoveAsync();

        Assert.Equal((Liked, 2), Heart(await SongAsync(arrived)));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private async Task<int?> UnlikeAsync(MusicHoarderDbContext db, int songId) =>
        Assert.IsAssignableFrom<IStatusCodeHttpResult>(await SongsEndpoints.UnlikeSong(
            songId, db, TestLibraryScope.For(Member), new TestCurrentUserAccessor(TestCurrentUserAccessor.FriendUser),
            _navidrome, new RecordingTrackSyncEnqueuer(), _spotify, default)).StatusCode;

    private async Task MoveAsync()
    {
        await using var db = _pg.NewContext();
        await TestReplacedState.For(db, _navidrome, _spotify, _sweep).MoveArrivedAsync(default);
    }

    private async Task ReplaceAsync(Guid owner, int songId)
    {
        await using var db = _pg.NewContext();
        var result = await Reports(db).ReplaceAsync(
            new QuotaHolder(owner, true), songId, SongReportReason.WrongVersion, null, default);
        Assert.Equal(SongReportOutcome.Reported, result.Outcome);
    }

    private SongReportService Reports(MusicHoarderDbContext db)
    {
        var fs = new MockFileSystem();
        var options = new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions
        {
            SourceDirectory = "/source", DestinationDirectory = "/dest", DownloadDirectory = "/downloads",
        });
        return new(db, fs, new LibraryDestinationCleaner(fs), options,
            new MutableOptionsMonitor<SlskdOptions>(new SlskdOptions()),
            new AudioAssetRegistry(options, TimeProvider.System, NullLogger<AudioAssetRegistry>.Instance),
            TestReplacedState.For(db, _navidrome, _spotify), NullLogger<SongReportService>.Instance);
    }

    private async Task<(int Song, int Request)> AddDownloadedAsync(Guid owner)
    {
        var song = await AddSongAsync(owner);
        return (song, await AddRequestAsync(owner, song, WishlistItemStatus.Downloaded));
    }

    private async Task<int> AddSongAsync(Guid owner)
    {
        await using var db = _pg.NewContext();
        var name = $"{++_files}.flac";
        var song = new SongMetadata
        {
            OwnerUserId = owner, SourcePath = $"/downloads/{name}", FileName = name, Extension = ".flac",
            Title = "Song", Artist = "Artist", FileSizeBytes = 1, LastModifiedUtc = Liked, IndexedAtUtc = Liked,
        };
        db.Songs.Add(song);
        await db.SaveChangesAsync();
        return song.Id;
    }

    private async Task<int> AddRequestAsync(Guid owner, int songId, WishlistItemStatus status)
    {
        await using var db = _pg.NewContext();
        var item = new WishlistItem
        {
            OwnerUserId = owner, Title = "Song", Artist = "Artist", Status = status, DownloadedSongId = songId,
            DownloadedFilePath = status == WishlistItemStatus.Downloaded
                ? (await db.Songs.SingleAsync(s => s.Id == songId)).SourcePath : null,
        };
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();
        return item.Id;
    }

    private async Task<int> ArriveAsync(int requestId)
    {
        await using var db = _pg.NewContext();
        var owner = (await db.WishlistItems.SingleAsync(w => w.Id == requestId)).OwnerUserId;
        var song = await AddSongAsync(owner);
        await LinkAsync(requestId, song, WishlistItemStatus.Downloaded);
        return song;
    }

    private async Task LinkAsync(int requestId, int songId, WishlistItemStatus status)
    {
        await using var db = _pg.NewContext();
        await db.WishlistItems.Where(w => w.Id == requestId).ExecuteUpdateAsync(u => u
            .SetProperty(w => w.Status, status).SetProperty(w => w.DownloadedSongId, songId));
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

    private async Task UseAsync(Guid owner, int songId, int plays)
    {
        await using var db = _pg.NewContext();
        var song = await db.Songs.SingleAsync(s => s.Id == songId);
        (song.LikedAtUtc, song.PlayCount, song.LastPlayedAtUtc) = (Liked, plays, plays > 0 ? Played : null);
        db.ListeningEvents.AddRange(Enumerable.Range(0, plays).Select(_ => Play(owner, songId)));
        db.SongSkips.Add(new SongSkip { UserId = owner, ClientId = Guid.NewGuid(), SongId = songId, SkippedAtUtc = Played, Title = "Heard as" });
        await db.SaveChangesAsync();
    }

    private static ListeningEvent Play(Guid user, int songId) =>
        new() { UserId = user, SongId = songId, PlayedAtUtc = Played, Title = "Heard as" };

    private async Task<SongMetadata> SongAsync(int id)
    {
        await using var db = _pg.NewContext();
        return await db.Songs.SingleAsync(s => s.Id == id);
    }

    private async Task<int[]> EntriesAsync(int playlistId)
    {
        await using var db = _pg.NewContext();
        return await db.PlaylistEntries.Where(e => e.PlaylistId == playlistId).OrderBy(e => e.Position).Select(e => e.SongId).ToArrayAsync();
    }

    private static (DateTime? LikedAtUtc, int PlayCount) Heart(SongMetadata song) => (song.LikedAtUtc, song.PlayCount);
}
