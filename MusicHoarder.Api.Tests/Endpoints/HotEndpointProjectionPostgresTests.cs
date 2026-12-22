using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Audio;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;
using MusicHoarder.Api.Tests.Sharing;
using Xunit.Abstractions;

namespace MusicHoarder.Api.Tests.Endpoints;

public sealed partial class HotEndpointProjectionPostgresTests(ITestOutputHelper output)
{
    private static CurrentUser Admin => new(TestUsers.OwnerId, "admin@test.local", UserRole.Admin, "Admin");
    private static CurrentUser Member => new(TestUsers.FriendId, "member@test.local", UserRole.Member, "Member", Capability.TrackListening);

    private static readonly string[] ForbiddenColumns =
    [
        "\"Fingerprint\"",
        "\"PlainLyrics\"",
        "\"SyncedLyrics\"",
        "\"TranscribedPlainLyrics\"",
        "\"LyricsLineTimingJson\"",
        "\"LastWrittenTagsJson\"",
    ];

    [PostgresFact]
    public async Task Hot_endpoints_avoid_wide_song_reads_and_users_lookups_on_owned_and_shared_songs()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var tempDir = Path.Combine(Path.GetTempPath(), $"mh-hot-ep-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var audioPath = Path.Combine(tempDir, "track.mp3");
        var videoPath = Path.Combine(tempDir, "clip.mp4");
        await File.WriteAllBytesAsync(audioPath, [0x49, 0x44, 0x33, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);
        await File.WriteAllBytesAsync(videoPath, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70]);

        try
        {
            int songId;
            await using (var seed = database.NewContext())
            {
                var song = NewBlobbySong(audioPath);
                seed.Songs.Add(song);
                await seed.SaveChangesAsync();
                songId = song.Id;

                seed.SongMusicVideos.Add(new SongMusicVideo
                {
                    SongId = songId,
                    FilePath = videoPath,
                    Status = MusicVideoStatus.Ready,
                    SyncSource = MusicVideoSyncSource.Manual,
                    SyncOffsetMs = 0,
                    FetchedAtUtc = DateTime.UtcNow,
                });
                seed.LibraryShareGrants.Add(new LibraryShareGrant
                {
                    OwnerUserId = TestUsers.OwnerId,
                    GranteeUserId = TestUsers.FriendId,
                    Scope = ShareGrantScope.Library,
                    CreatedAtUtc = DateTime.UtcNow,
                });
                await seed.SaveChangesAsync();
            }

            var violations = new List<string>();

            // Owned endpoints
            await VerifyEndpointAsync(database, Admin, "Owned StreamSong", async db =>
            {
                var res = await SongsEndpoints.StreamSong(
                    songId, null, db, TestLibraryScope.For(Admin), new FakePcmDecoder(), CancellationToken.None);
                await DisposeStreamIfNeededAsync(res);
                Assert.IsType<FileStreamHttpResult>(res);
            }, isShared: false, violations: violations);

            await VerifyEndpointAsync(database, Admin, "Owned GetVideoInfo", async db =>
            {
                var res = await MusicVideoEndpoints.GetVideoInfo(
                    songId, db, TestLibraryScope.For(Admin), CancellationToken.None);
                Assert.Equal(StatusCodes.Status200OK, StatusOf(res));
            }, isShared: false, violations: violations);

            await VerifyEndpointAsync(database, Admin, "Owned StreamVideo", async db =>
            {
                var res = await MusicVideoEndpoints.StreamVideo(
                    songId, db, TestLibraryScope.For(Admin), CancellationToken.None);
                await DisposeStreamIfNeededAsync(res);
                Assert.IsType<FileStreamHttpResult>(res);
            }, isShared: false, violations: violations);

            await VerifyEndpointAsync(database, Admin, "Owned LikeSong", async db =>
            {
                var nav = new RecordingNavidromeEnqueuer();
                var sync = new RecordingTrackSyncEnqueuer();
                var spotify = new RecordingSpotifyLikeTrigger();
                var res = await SongsEndpoints.LikeSong(
                    songId, db, TestLibraryScope.For(Admin), new TestCurrentUserAccessor(Admin),
                    nav, sync, spotify, CancellationToken.None);
                Assert.Equal(StatusCodes.Status200OK, StatusOf(res));
                Assert.Single(nav.Calls);
                Assert.Single(sync.Calls);
                Assert.Single(spotify.Wakes);
            }, isShared: false, violations: violations, expectSingleSongsUpdate: true);

            await VerifyEndpointAsync(database, Admin, "Owned UnlikeSong", async db =>
            {
                var nav = new RecordingNavidromeEnqueuer();
                var sync = new RecordingTrackSyncEnqueuer();
                var spotify = new RecordingSpotifyLikeTrigger();
                var res = await SongsEndpoints.UnlikeSong(
                    songId, db, TestLibraryScope.For(Admin), new TestCurrentUserAccessor(Admin),
                    nav, sync, spotify, CancellationToken.None);
                Assert.Equal(StatusCodes.Status200OK, StatusOf(res));
                Assert.Single(nav.Calls);
                Assert.Single(sync.Calls);
                Assert.Single(spotify.Wakes);
            }, isShared: false, violations: violations, expectSingleSongsUpdate: true);

            // Shared endpoints
            await VerifyEndpointAsync(database, Member, "Shared StreamSong", async db =>
            {
                var res = await SongsEndpoints.StreamSong(
                    songId, null, db, TestLibraryScope.For(Member), new FakePcmDecoder(), CancellationToken.None);
                await DisposeStreamIfNeededAsync(res);
                Assert.IsType<FileStreamHttpResult>(res);
            }, isShared: true, violations: violations);

            await VerifyEndpointAsync(database, Member, "Shared GetVideoInfo", async db =>
            {
                var res = await MusicVideoEndpoints.GetVideoInfo(
                    songId, db, TestLibraryScope.For(Member), CancellationToken.None);
                Assert.Equal(StatusCodes.Status200OK, StatusOf(res));
            }, isShared: true, violations: violations);

            await VerifyEndpointAsync(database, Member, "Shared StreamVideo", async db =>
            {
                var res = await MusicVideoEndpoints.StreamVideo(
                    songId, db, TestLibraryScope.For(Member), CancellationToken.None);
                await DisposeStreamIfNeededAsync(res);
                Assert.IsType<FileStreamHttpResult>(res);
            }, isShared: true, violations: violations);

            await VerifyEndpointAsync(database, Member, "Shared LikeSong", async db =>
            {
                var nav = new RecordingNavidromeEnqueuer();
                var sync = new RecordingTrackSyncEnqueuer();
                var spotify = new RecordingSpotifyLikeTrigger();
                var res = await SongsEndpoints.LikeSong(
                    songId, db, TestLibraryScope.For(Member), new TestCurrentUserAccessor(Member),
                    nav, sync, spotify, CancellationToken.None);
                Assert.Equal(StatusCodes.Status200OK, StatusOf(res));
                Assert.Empty(nav.Calls);
                Assert.Empty(sync.Calls);
                Assert.Empty(spotify.Wakes);
            }, isShared: true, violations: violations);

            await VerifyEndpointAsync(database, Member, "Shared UnlikeSong", async db =>
            {
                var nav = new RecordingNavidromeEnqueuer();
                var sync = new RecordingTrackSyncEnqueuer();
                var spotify = new RecordingSpotifyLikeTrigger();
                var res = await SongsEndpoints.UnlikeSong(
                    songId, db, TestLibraryScope.For(Member), new TestCurrentUserAccessor(Member),
                    nav, sync, spotify, CancellationToken.None);
                Assert.Equal(StatusCodes.Status200OK, StatusOf(res));
                Assert.Empty(nav.Calls);
                Assert.Empty(sync.Calls);
                Assert.Empty(spotify.Wakes);
            }, isShared: true, violations: violations);

            Assert.Empty(violations);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [PostgresFact]
    public async Task Owned_like_and_unlike_bump_only_ListVersion_and_are_idempotent()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        int songId;
        long v0List;
        long v0Name;

        await using (var seed = database.NewContext())
        {
            var song = NewBlobbySong("/music/like-version.mp3");
            seed.Songs.Add(song);
            await seed.SaveChangesAsync();
            songId = song.Id;

            v0List = await ReadVersionAsync(seed, songId, RowVersions.List);
            v0Name = await ReadVersionAsync(seed, songId, RowVersions.Names);
        }

        // 1. First LikeSong flips LikedAtUtc, bumps ListVersion only, enqueues sync.
        DateTime? firstLikedAt;
        await using (var db = database.NewContextFor(Admin))
        {
            var nav = new RecordingNavidromeEnqueuer();
            var sync = new RecordingTrackSyncEnqueuer();
            var spotify = new RecordingSpotifyLikeTrigger();
            var res = await SongsEndpoints.LikeSong(
                songId, db, TestLibraryScope.For(Admin), new TestCurrentUserAccessor(Admin),
                nav, sync, spotify, CancellationToken.None);
            Assert.Equal(StatusCodes.Status200OK, StatusOf(res));
            firstLikedAt = LikedAtOf(res);
            Assert.NotNull(firstLikedAt);
            Assert.Equal([(songId, TestUsers.OwnerId)], nav.Calls);
            Assert.Equal([(songId, TestUsers.OwnerId)], sync.Calls);
            Assert.Equal([TestUsers.OwnerId], spotify.Wakes);
        }

        long v1List;
        DateTime? storedLikedAt;
        await using (var check = database.NewContext())
        {
            v1List = await ReadVersionAsync(check, songId, RowVersions.List);
            var v1Name = await ReadVersionAsync(check, songId, RowVersions.Names);
            Assert.True(v1List > v0List);
            Assert.Equal(v0Name, v1Name);
            storedLikedAt = await check.Songs.IgnoreQueryFilters()
                .Where(s => s.Id == songId)
                .Select(s => s.LikedAtUtc)
                .SingleAsync();
            Assert.NotNull(storedLikedAt);
            Assert.True(Math.Abs((firstLikedAt!.Value - storedLikedAt.Value).Ticks) < TimeSpan.TicksPerMicrosecond);
        }

        // 2. Repeated LikeSong is idempotent: returns original timestamp, no re-enqueue, no version bump.
        await using (var db = database.NewContextFor(Admin))
        {
            var nav = new RecordingNavidromeEnqueuer();
            var sync = new RecordingTrackSyncEnqueuer();
            var spotify = new RecordingSpotifyLikeTrigger();
            var res = await SongsEndpoints.LikeSong(
                songId, db, TestLibraryScope.For(Admin), new TestCurrentUserAccessor(Admin),
                nav, sync, spotify, CancellationToken.None);
            Assert.Equal(StatusCodes.Status200OK, StatusOf(res));
            Assert.Equal(storedLikedAt, LikedAtOf(res));
            Assert.Empty(nav.Calls);
            Assert.Empty(sync.Calls);
            Assert.Empty(spotify.Wakes);
        }

        await using (var check = database.NewContext())
        {
            Assert.Equal(v1List, await ReadVersionAsync(check, songId, RowVersions.List));
            Assert.Equal(v0Name, await ReadVersionAsync(check, songId, RowVersions.Names));
        }

        // 3. First UnlikeSong clears LikedAtUtc, bumps ListVersion only, enqueues sync.
        await using (var db = database.NewContextFor(Admin))
        {
            var nav = new RecordingNavidromeEnqueuer();
            var sync = new RecordingTrackSyncEnqueuer();
            var spotify = new RecordingSpotifyLikeTrigger();
            var res = await SongsEndpoints.UnlikeSong(
                songId, db, TestLibraryScope.For(Admin), new TestCurrentUserAccessor(Admin),
                nav, sync, spotify, CancellationToken.None);
            Assert.Equal(StatusCodes.Status200OK, StatusOf(res));
            Assert.Null(LikedAtOf(res));
            Assert.Equal([(songId, TestUsers.OwnerId)], nav.Calls);
            Assert.Equal([(songId, TestUsers.OwnerId)], sync.Calls);
            Assert.Equal([TestUsers.OwnerId], spotify.Wakes);
        }

        long v2List;
        await using (var check = database.NewContext())
        {
            v2List = await ReadVersionAsync(check, songId, RowVersions.List);
            var v2Name = await ReadVersionAsync(check, songId, RowVersions.Names);
            Assert.True(v2List > v1List);
            Assert.Equal(v0Name, v2Name);
        }

        // 4. Repeated UnlikeSong is idempotent: no re-enqueue, no version bump.
        await using (var db = database.NewContextFor(Admin))
        {
            var nav = new RecordingNavidromeEnqueuer();
            var sync = new RecordingTrackSyncEnqueuer();
            var spotify = new RecordingSpotifyLikeTrigger();
            var res = await SongsEndpoints.UnlikeSong(
                songId, db, TestLibraryScope.For(Admin), new TestCurrentUserAccessor(Admin),
                nav, sync, spotify, CancellationToken.None);
            Assert.Equal(StatusCodes.Status200OK, StatusOf(res));
            Assert.Null(LikedAtOf(res));
            Assert.Empty(nav.Calls);
            Assert.Empty(sync.Calls);
            Assert.Empty(spotify.Wakes);
        }

        await using (var check = database.NewContext())
        {
            Assert.Equal(v2List, await ReadVersionAsync(check, songId, RowVersions.List));
        }
    }

    [PostgresFact]
    public async Task Owned_like_and_unlike_return_404_when_song_is_soft_deleted_before_update()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        int songForLike;
        int songForUnlike;

        await using (var seed = database.NewContext())
        {
            var s1 = NewBlobbySong("/music/race-like.mp3");
            var s2 = NewBlobbySong("/music/race-unlike.mp3");
            s2.LikedAtUtc = DateTime.UtcNow;
            seed.Songs.AddRange(s1, s2);
            await seed.SaveChangesAsync();
            songForLike = s1.Id;
            songForUnlike = s2.Id;
        }

        var deleteBeforeLike = new SoftDeleteBeforeUpdateInterceptor(async () =>
        {
            await using var rival = database.NewContext();
            var row = await rival.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == songForLike);
            row.DeletedAtUtc = DateTime.UtcNow;
            await rival.SaveChangesAsync();
        });

        await using (var db = database.NewContextFor(Admin, deleteBeforeLike))
        {
            var nav = new RecordingNavidromeEnqueuer();
            var sync = new RecordingTrackSyncEnqueuer();
            var spotify = new RecordingSpotifyLikeTrigger();
            var res = await SongsEndpoints.LikeSong(
                songForLike, db, TestLibraryScope.For(Admin), new TestCurrentUserAccessor(Admin),
                nav, sync, spotify, CancellationToken.None);
            Assert.Equal(StatusCodes.Status404NotFound, StatusOf(res));
            Assert.Empty(nav.Calls);
            Assert.Empty(sync.Calls);
            Assert.Empty(spotify.Wakes);
        }

        var deleteBeforeUnlike = new SoftDeleteBeforeUpdateInterceptor(async () =>
        {
            await using var rival = database.NewContext();
            var row = await rival.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == songForUnlike);
            row.DeletedAtUtc = DateTime.UtcNow;
            await rival.SaveChangesAsync();
        });

        await using (var db = database.NewContextFor(Admin, deleteBeforeUnlike))
        {
            var nav = new RecordingNavidromeEnqueuer();
            var sync = new RecordingTrackSyncEnqueuer();
            var spotify = new RecordingSpotifyLikeTrigger();
            var res = await SongsEndpoints.UnlikeSong(
                songForUnlike, db, TestLibraryScope.For(Admin), new TestCurrentUserAccessor(Admin),
                nav, sync, spotify, CancellationToken.None);
            Assert.Equal(StatusCodes.Status404NotFound, StatusOf(res));
            Assert.Empty(nav.Calls);
            Assert.Empty(sync.Calls);
            Assert.Empty(spotify.Wakes);
        }
    }

    private async Task VerifyEndpointAsync(
        PostgresTestDatabase database,
        CurrentUser user,
        string label,
        Func<MusicHoarderDbContext, Task> invoke,
        bool isShared,
        List<string> violations,
        bool expectSingleSongsUpdate = false)
    {
        var capture = new SqlCaptureInterceptor();
        await using var db = database.NewContextFor(user, capture);
        await invoke(db);

        var songsSelects = capture.Commands
            .Where(c => c.Sql.Contains("FROM \"Songs\"", StringComparison.Ordinal) && c.Sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var songsColCounts = songsSelects.Select(c => CountProjectedColumns(c.Sql)).ToList();
        var totalSongsBytes = songsSelects.Sum(c => c.RowBytes);

        output.WriteLine(
            $"{label,-20} | queries={capture.Commands.Count} | songsSelects={songsSelects.Count} " +
            $"| songsCols=[{string.Join(",", songsColCounts)}] | songsRowBytes={totalSongsBytes}");

        foreach (var cmd in capture.Commands)
        {
            foreach (var forbidden in ForbiddenColumns)
            {
                if (cmd.Sql.Contains(forbidden, StringComparison.Ordinal))
                    violations.Add($"{label}: SQL referenced forbidden column {forbidden}");
            }

            if (isShared && cmd.Sql.Contains("FROM \"Users\"", StringComparison.Ordinal))
                violations.Add($"{label}: shared song request queried Users");
        }

        if (expectSingleSongsUpdate)
        {
            var updates = capture.Commands
                .Where(c => c.Sql.Contains("UPDATE \"Songs\"", StringComparison.Ordinal))
                .ToList();
            if (updates.Count != 1)
                violations.Add($"{label}: expected 1 UPDATE Songs, got {updates.Count}");
            else
            {
                if (!updates[0].Sql.Contains("\"OwnerUserId\"", StringComparison.Ordinal))
                    violations.Add($"{label}: UPDATE Songs missing OwnerUserId tenancy filter");
                if (!updates[0].Sql.Contains("\"LikedAtUtc\"", StringComparison.Ordinal))
                    violations.Add($"{label}: UPDATE Songs missing LikedAtUtc");
            }
        }
    }

    private static int CountProjectedColumns(string sql)
    {
        if (sql.Contains("SELECT EXISTS", StringComparison.OrdinalIgnoreCase))
            return 0;

        var match = SelectListRegex().Match(sql);
        if (!match.Success)
            return 0;

        var list = match.Groups[1].Value;
        return list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
    }

    [GeneratedRegex(@"SELECT\s+(.*?)\s+FROM\s+""Songs""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex SelectListRegex();

    private static async Task<long> ReadVersionAsync(MusicHoarderDbContext db, int songId, string column) =>
        await db.Songs.IgnoreQueryFilters()
            .Where(s => s.Id == songId)
            .Select(s => EF.Property<long>(s, column))
            .SingleAsync();

    private static SongMetadata NewBlobbySong(string filePath) => new()
    {
        OwnerUserId = TestUsers.OwnerId,
        SourcePath = filePath,
        DestinationPath = filePath,
        FileSizeBytes = 1024,
        FileName = Path.GetFileName(filePath),
        Extension = ".mp3",
        Title = "One More Time",
        Artist = "Daft Punk",
        AlbumArtist = "Daft Punk",
        Album = "Discovery",
        Genre = "House",
        DurationSeconds = 320,
        LibraryBuildStatus = LibraryBuildStatus.Done,
        Fingerprint = new string('F', 10_000),
        PlainLyrics = new string('P', 4_000),
        SyncedLyrics = new string('S', 6_000),
        LastWrittenTagsJson = new string('T', 2_000),
        LastModifiedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        IndexedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
    };

    private static int StatusOf(IResult result) =>
        result is IStatusCodeHttpResult s && s.StatusCode is int code ? code : -1;

    private static DateTime? LikedAtOf(IResult result)
    {
        var value = result.GetType().GetProperty("Value")?.GetValue(result);
        return (DateTime?)value?.GetType().GetProperty("LikedAtUtc")?.GetValue(value);
    }

    private static async Task DisposeStreamIfNeededAsync(IResult result)
    {
        if (result is FileStreamHttpResult fs)
            await fs.FileStream.DisposeAsync();
    }

    private sealed record CapturedCommand(string Sql, long RowBytes);

    private sealed class SqlCaptureInterceptor : DbCommandInterceptor
    {
        public List<CapturedCommand> Commands { get; } = [];

        public override DbDataReader ReaderExecuted(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
        {
            Commands.Add(new CapturedCommand(command.CommandText, MeasureRowBytes(command)));
            return result;
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(new CapturedCommand(command.CommandText, MeasureRowBytes(command)));
            return new ValueTask<DbDataReader>(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Commands.Add(new CapturedCommand(command.CommandText, 0));
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(new CapturedCommand(command.CommandText, 0));
            return new ValueTask<InterceptionResult<int>>(result);
        }

        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        {
            Commands.Add(new CapturedCommand(command.CommandText, 0));
            return result;
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(new CapturedCommand(command.CommandText, 0));
            return new ValueTask<InterceptionResult<object>>(result);
        }

        private static long MeasureRowBytes(DbCommand command)
        {
            if (!command.CommandText.Contains("FROM \"Songs\"", StringComparison.Ordinal)
                || !command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                || command.CommandText.Contains("SELECT EXISTS", StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            // Re-run on a cloned command? No — use a lightweight estimate only when needed,
            // or open a separate reader? Better: clone connection string to avoid interfering with active reader.
            if (command.Connection is not ICloneable cloneable)
                return 0;

            using var cloneConn = (DbConnection)cloneable.Clone();
            cloneConn.Open();
            using var cloneCmd = cloneConn.CreateCommand();
            cloneCmd.CommandText = command.CommandText;
            foreach (DbParameter p in command.Parameters)
            {
                var cp = cloneCmd.CreateParameter();
                cp.ParameterName = p.ParameterName;
                cp.Value = p.Value;
                cloneCmd.Parameters.Add(cp);
            }

            long total = 0;
            using var reader = cloneCmd.ExecuteReader();
            while (reader.Read())
            {
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    if (reader.IsDBNull(i)) continue;
                    var val = reader.GetValue(i);
                    total += val switch
                    {
                        string s => Encoding.UTF8.GetByteCount(s),
                        byte[] b => b.Length,
                        Guid => 16,
                        long or double or DateTime or DateTimeOffset => 8,
                        int or float => 4,
                        short => 2,
                        bool or byte => 1,
                        _ => Encoding.UTF8.GetByteCount(val.ToString() ?? ""),
                    };
                }
            }
            return total;
        }
    }

    private sealed class SoftDeleteBeforeUpdateInterceptor(Func<Task> softDelete) : DbCommandInterceptor
    {
        private int _fired;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE \"Songs\"", StringComparison.Ordinal)
                && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                await softDelete();
            }
            return result;
        }
    }
}
