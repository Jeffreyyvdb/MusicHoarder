using System.Data.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;
using MusicHoarder.Api.Tests.Sharing;

namespace MusicHoarder.Api.Tests.Listening;

public sealed class ReportPlayedPostgresTests
{
    private static CurrentUser Admin => new(TestUsers.OwnerId, "admin@test.local", UserRole.Admin, "Admin");
    private static CurrentUser Member => new(TestUsers.FriendId, "member@test.local", UserRole.Member, "Member", Capability.TrackListening);

    [PostgresFact]
    public async Task Owner_play_increments_atomically_records_events_and_bumps_only_ListVersion()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        int songId;
        long initialListVersion;
        long initialNameVersion;

        await using (var seed = database.NewContext())
        {
            var song = NewSong("/music/one.mp3", "one.mp3");
            seed.Songs.Add(song);
            await seed.SaveChangesAsync();
            songId = song.Id;

            initialListVersion = await seed.Songs.IgnoreQueryFilters()
                .Where(s => s.Id == songId)
                .Select(s => EF.Property<long>(s, RowVersions.List))
                .SingleAsync();
            initialNameVersion = await seed.Songs.IgnoreQueryFilters()
                .Where(s => s.Id == songId)
                .Select(s => EF.Property<long>(s, RowVersions.Names))
                .SingleAsync();
        }

        // Fire concurrent plays against the same song row — atomic UPDATE must not lose any increment.
        const int plays = 6;
        var results = await Task.WhenAll(Enumerable.Range(0, plays).Select(async _ =>
        {
            await using var db = database.NewContextFor(Admin);
            return await SongsEndpoints.ReportPlayed(
                songId, db, TestLibraryScope.For(Admin), new TestCurrentUserAccessor(Admin), CancellationToken.None);
        }));

        Assert.All(results, r => Assert.Equal(StatusCodes.Status200OK, StatusOf(r)));

        await using var verify = database.NewContext();
        var updated = await verify.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == songId);
        Assert.Equal(plays, updated.PlayCount);
        Assert.NotNull(updated.LastPlayedAtUtc);

        var listVersionAfter = await verify.Songs.IgnoreQueryFilters()
            .Where(s => s.Id == songId)
            .Select(s => EF.Property<long>(s, RowVersions.List))
            .SingleAsync();
        var nameVersionAfter = await verify.Songs.IgnoreQueryFilters()
            .Where(s => s.Id == songId)
            .Select(s => EF.Property<long>(s, RowVersions.Names))
            .SingleAsync();
        Assert.True(listVersionAfter > initialListVersion);
        Assert.Equal(initialNameVersion, nameVersionAfter);

        var events = await verify.ListeningEvents.IgnoreQueryFilters().ToListAsync();
        Assert.Equal(plays, events.Count);
        Assert.All(events, e =>
        {
            Assert.Equal(TestUsers.OwnerId, e.UserId);
            Assert.Equal(songId, e.SongId);
            Assert.Equal("One More Time", e.Title);
            Assert.Equal("Daft Punk", e.Artist);
            Assert.Equal("Discovery", e.Album);
            Assert.Equal("House", e.Genre);
            Assert.Equal(320, e.DurationSeconds);
        });
    }

    [PostgresFact]
    public async Task Grantee_play_upserts_user_song_state_preserving_like_and_handles_first_play_race()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        int likedSongId;
        int unlikedSongId;
        var likedAt = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);

        await using (var seed = database.NewContext())
        {
            var likedSong = NewSong("/music/liked.mp3", "liked.mp3");
            var unlikedSong = NewSong("/music/unliked.mp3", "unliked.mp3");
            seed.Songs.AddRange(likedSong, unlikedSong);
            await seed.SaveChangesAsync();
            likedSongId = likedSong.Id;
            unlikedSongId = unlikedSong.Id;

            seed.LibraryShareGrants.Add(new LibraryShareGrant
            {
                OwnerUserId = TestUsers.OwnerId,
                GranteeUserId = TestUsers.FriendId,
                Scope = ShareGrantScope.Album,
                ArtistKey = "daft punk",
                AlbumKey = "discovery",
                CreatedAtUtc = DateTime.UtcNow,
            });
            seed.UserSongStates.Add(new UserSongState
            {
                UserId = TestUsers.FriendId,
                SongId = likedSongId,
                LikedAtUtc = likedAt,
                PlayCount = 0,
            });
            await seed.SaveChangesAsync();
        }

        // Play the already-liked shared song once (must preserve LikedAtUtc) and race 6 concurrent
        // first plays on the unliked shared song (ON CONFLICT must keep all 6 increments).
        await using (var db = database.NewContextFor(Member))
        {
            var res = await SongsEndpoints.ReportPlayed(
                likedSongId, db, TestLibraryScope.For(Member), new TestCurrentUserAccessor(Member), CancellationToken.None);
            Assert.Equal(StatusCodes.Status200OK, StatusOf(res));
        }

        const int concurrentPlays = 6;
        var raceResults = await Task.WhenAll(Enumerable.Range(0, concurrentPlays).Select(async _ =>
        {
            await using var db = database.NewContextFor(Member);
            return await SongsEndpoints.ReportPlayed(
                unlikedSongId, db, TestLibraryScope.For(Member), new TestCurrentUserAccessor(Member), CancellationToken.None);
        }));
        Assert.All(raceResults, r => Assert.Equal(StatusCodes.Status200OK, StatusOf(r)));

        await using var verify = database.NewContext();
        var likedState = await verify.UserSongStates.IgnoreQueryFilters()
            .SingleAsync(s => s.UserId == TestUsers.FriendId && s.SongId == likedSongId);
        Assert.Equal(1, likedState.PlayCount);
        Assert.Equal(likedAt, likedState.LikedAtUtc);
        Assert.NotNull(likedState.LastPlayedAtUtc);

        var racedState = await verify.UserSongStates.IgnoreQueryFilters()
            .SingleAsync(s => s.UserId == TestUsers.FriendId && s.SongId == unlikedSongId);
        Assert.Equal(concurrentPlays, racedState.PlayCount);
        Assert.Null(racedState.LikedAtUtc);

        // Owner's song rows must remain untouched.
        var ownerSongs = await verify.Songs.IgnoreQueryFilters().ToListAsync();
        Assert.All(ownerSongs, s =>
        {
            Assert.Equal(0, s.PlayCount);
            Assert.Null(s.LastPlayedAtUtc);
        });
        var events = await verify.ListeningEvents.IgnoreQueryFilters().ToListAsync();
        Assert.Equal(1 + concurrentPlays, events.Count);
        Assert.All(events, e =>
        {
            Assert.Equal(TestUsers.FriendId, e.UserId);
            Assert.Equal("One More Time", e.Title);
        });
    }

    [PostgresFact]
    public async Task Soft_deleted_or_ungranted_song_returns_404_and_writes_nothing()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        int deletedId;
        int ungrantedId;

        await using (var seed = database.NewContext())
        {
            var deleted = NewSong("/music/deleted.mp3", "deleted.mp3");
            deleted.DeletedAtUtc = DateTime.UtcNow;
            var ungranted = NewSong("/music/private.mp3", "private.mp3");
            seed.Songs.AddRange(deleted, ungranted);
            await seed.SaveChangesAsync();
            deletedId = deleted.Id;
            ungrantedId = ungranted.Id;
        }

        await using (var db = database.NewContextFor(Admin))
        {
            var r = await SongsEndpoints.ReportPlayed(
                deletedId, db, TestLibraryScope.For(Admin), new TestCurrentUserAccessor(Admin), CancellationToken.None);
            Assert.Equal(StatusCodes.Status404NotFound, StatusOf(r));
        }

        await using (var db = database.NewContextFor(Member))
        {
            var r = await SongsEndpoints.ReportPlayed(
                ungrantedId, db, TestLibraryScope.For(Member), new TestCurrentUserAccessor(Member), CancellationToken.None);
            Assert.Equal(StatusCodes.Status404NotFound, StatusOf(r));
        }

        await using var verify = database.NewContext();
        Assert.Empty(await verify.ListeningEvents.IgnoreQueryFilters().ToListAsync());
        Assert.Empty(await verify.UserSongStates.IgnoreQueryFilters().ToListAsync());
    }

    [PostgresFact]
    public async Task Own_song_soft_deleted_between_lookup_and_update_returns_404_and_writes_no_event()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        int songId;

        await using (var seed = database.NewContext())
        {
            var song = NewSong("/music/raced-delete.mp3", "raced-delete.mp3");
            seed.Songs.Add(song);
            await seed.SaveChangesAsync();
            songId = song.Id;
        }

        var deleter = new SoftDeleteBeforeUpdateInterceptor(async () =>
        {
            await using var rival = database.NewContext();
            var row = await rival.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == songId);
            row.DeletedAtUtc = DateTime.UtcNow;
            await rival.SaveChangesAsync();
        });

        await using (var db = database.NewContextFor(Admin, deleter))
        {
            var result = await SongsEndpoints.ReportPlayed(
                songId, db, TestLibraryScope.For(Admin), new TestCurrentUserAccessor(Admin), CancellationToken.None);
            Assert.Equal(StatusCodes.Status404NotFound, StatusOf(result));
        }

        await using var verify = database.NewContext();
        var updated = await verify.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == songId);
        Assert.Equal(0, updated.PlayCount);
        Assert.Empty(await verify.ListeningEvents.IgnoreQueryFilters().ToListAsync());
    }

    [PostgresFact]
    public async Task Async_commit_is_enabled_inside_play_transaction_and_reverts_after_commit()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        int songId;

        await using (var seed = database.NewContext())
        {
            var song = NewSong("/music/sync.mp3", "sync.mp3");
            seed.Songs.Add(song);
            await seed.SaveChangesAsync();
            songId = song.Id;
        }

        var probe = new SynchronousCommitProbe();
        await using var db = database.NewContextFor(Admin, probe);
        // Pin one physical connection open across the call so Npgsql never returns it to the pool
        // (and runs DISCARD ALL) between CommitAsync and the post-commit SHOW check.
        await db.Database.OpenConnectionAsync();
        var before = (await db.Database
            .SqlQueryRaw<string>("SHOW synchronous_commit")
            .ToListAsync())
            .Single();

        var result = await SongsEndpoints.ReportPlayed(
            songId, db, TestLibraryScope.For(Admin), new TestCurrentUserAccessor(Admin), CancellationToken.None);

        Assert.Equal(StatusCodes.Status200OK, StatusOf(result));
        Assert.Equal("off", probe.ValueDuringInsert);

        var after = (await db.Database
            .SqlQueryRaw<string>("SHOW synchronous_commit")
            .ToListAsync())
            .Single();
        Assert.Equal(before, after);
    }

    private sealed class SoftDeleteBeforeUpdateInterceptor(Func<Task> softDelete) : DbCommandInterceptor
    {
        private bool _done;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (!_done && command.CommandText.Contains("UPDATE \"Songs\"", StringComparison.Ordinal))
            {
                _done = true;
                await softDelete();
            }

            return result;
        }
    }

    private sealed class SynchronousCommitProbe : DbCommandInterceptor
    {
        public string? ValueDuringInsert { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (ValueDuringInsert is null
                && command.CommandText.Contains("ListeningEvents", StringComparison.Ordinal)
                && command.Connection is not null)
            {
                await using var check = command.Connection.CreateCommand();
                check.Transaction = command.Transaction;
                check.CommandText = "SHOW synchronous_commit";
                ValueDuringInsert = (string?)await check.ExecuteScalarAsync(cancellationToken);
            }

            return result;
        }
    }

    private static SongMetadata NewSong(string sourcePath, string fileName) => new()
    {
        OwnerUserId = TestUsers.OwnerId,
        SourcePath = sourcePath,
        FileName = fileName,
        Extension = ".mp3",
        FileSizeBytes = 1,
        Artist = "Daft Punk",
        Album = "Discovery",
        Title = "One More Time",
        Genre = "House",
        DurationSeconds = 320,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
    };

    private static int StatusOf(IResult result) =>
        result is IStatusCodeHttpResult s ? s.StatusCode ?? StatusCodes.Status200OK : StatusCodes.Status200OK;
}
