using System.Collections;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Listening;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;
using Npgsql;
using NpgsqlTypes;
using Xunit.Abstractions;

namespace MusicHoarder.Api.Tests.Listening;

public sealed class ListeningStatsPostgresTests(ITestOutputHelper output)
{
    private static CurrentUser Admin => new(TestUsers.OwnerId, "admin@test.local", UserRole.Admin, "Admin");

    [PostgresFact]
    public async Task Sql_rollups_match_legacy_in_memory_calculation_on_postgres_across_offsets_and_session_timezones()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var now = ListeningStatsRollupTests.FixedNow;

        await using (var seed = database.NewContext())
        {
            ListeningStatsRollupTests.SeedParityDataset(seed, now);
            await seed.SaveChangesAsync();
        }

        // Verify under both UTC and a non-UTC PostgreSQL session timezone to guarantee zero
        // session-timezone drift in SQL local-date / local-hour rollups.
        (string Label, string SetSql)[] sessionTimeZones =
        [
            ("UTC", "SET TIME ZONE 'UTC'"),
            ("America/Los_Angeles", "SET TIME ZONE 'America/Los_Angeles'"),
        ];
        (string Range, int Offset)[] cases =
        [
            ("4w", 0),
            ("4w", 120),
            ("4w", -480),
            ("4w", 330),
            ("6m", -300),
            ("1y", 540),
            ("all", 0),
            ("all", 120),
            ("all", -480),
        ];

        foreach (var (_, setSql) in sessionTimeZones)
        {
            await using var db = database.NewContextFor(Admin);
            await db.Database.OpenConnectionAsync();
            try
            {
                await db.Database.ExecuteSqlRawAsync(setSql);

                foreach (var (range, offset) in cases)
                {
                    var actual = Assert.IsType<Ok<ListeningStats>>(
                        await ListeningEndpoints.GetStatsAt(db, now, CancellationToken.None, range, offset)).Value!;
                    var expected = await LegacyListeningStatsReference.ComputeFromDbAsync(
                        db, now, range, offset, CancellationToken.None);

                    ListeningStatsRollupTests.AssertStatsEqual(expected, actual);
                }
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
    }

    [PostgresFact]
    public async Task GetStats_bounds_database_rows_read_per_request_instead_of_materializing_raw_history()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var now = ListeningStatsRollupTests.FixedNow;

        await BulkSeedAsync(
            database,
            userId: TestUsers.OwnerId,
            nowUtc: now,
            playCount: 5_000,
            skipCount: 500,
            distinctSongs: 40,
            spanDays: 60);

        var counter = new RowCountingInterceptor();
        await using var db = database.NewContextFor(Admin, counter);

        var stats = Assert.IsType<Ok<ListeningStats>>(
            await ListeningEndpoints.GetStatsAt(db, now, CancellationToken.None, "all", 120)).Value!;

        output.WriteLine($"5,000 plays + 500 skips across 40 songs -> {counter.TotalRowsRead} rows read across {counter.CommandCount} SQL queries.");

        Assert.Equal(5_000, stats.Totals.Streams);
        Assert.Equal(500, stats.Skips.Total);
        // Raw materialization would read > 5,500 rows (plus 50 recent). SQL rollups scale with
        // distinct songs (40) + active day-hour buckets + top-10 skip positions + recent (50).
        Assert.True(
            counter.TotalRowsRead < 1_000,
            $"Expected bounded rows read (< 1,000) for 5,500 raw events, but read {counter.TotalRowsRead} rows.");
    }

    [PostgresFact]
    public async Task Large_history_reads_a_third_of_the_rows_and_answers_the_same()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var now = ListeningStatsRollupTests.FixedNow;

        const int playCount = 50_000;
        const int skipCount = 5_000;
        const int distinctSongs = 2_000;

        await BulkSeedAsync(
            database,
            userId: TestUsers.OwnerId,
            nowUtc: now,
            playCount: playCount,
            skipCount: skipCount,
            distinctSongs: distinctSongs,
            spanDays: 1_095);

        // Warm up EF query compilation & Postgres buffer pool for both paths
        await using (var warmup = database.NewContextFor(Admin))
        {
            _ = await ListeningEndpoints.GetStatsAt(warmup, now, CancellationToken.None, "all", 120);
            _ = await LegacyListeningStatsReference.ComputeFromDbAsync(warmup, now, "all", 120, CancellationToken.None);
        }

        var legacyCounter = new RowCountingInterceptor();
        ListeningStats legacyStats;
        long legacyAlloc;
        TimeSpan legacyElapsed;
        await using (var legacyDb = database.NewContextFor(Admin, legacyCounter))
        {
            var allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            var sw = Stopwatch.StartNew();
            legacyStats = await LegacyListeningStatsReference.ComputeFromDbAsync(
                legacyDb, now, "all", 120, CancellationToken.None);
            sw.Stop();
            legacyAlloc = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
            legacyElapsed = sw.Elapsed;
        }

        var rollupCounter = new RowCountingInterceptor();
        ListeningStats rollupStats;
        long rollupAlloc;
        TimeSpan rollupElapsed;
        await using (var rollupDb = database.NewContextFor(Admin, rollupCounter))
        {
            var allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            var sw = Stopwatch.StartNew();
            rollupStats = Assert.IsType<Ok<ListeningStats>>(
                await ListeningEndpoints.GetStatsAt(rollupDb, now, CancellationToken.None, "all", 120)).Value!;
            sw.Stop();
            rollupAlloc = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
            rollupElapsed = sw.Elapsed;
        }

        output.WriteLine($"Dataset: {playCount:N0} plays, {skipCount:N0} skips, {distinctSongs:N0} songs (3 years)");
        output.WriteLine($"Legacy:  rows={legacyCounter.TotalRowsRead:N0}, alloc={legacyAlloc / 1024.0:N1} KB, latency={legacyElapsed.TotalMilliseconds:N1} ms");
        output.WriteLine($"Rollups: rows={rollupCounter.TotalRowsRead:N0}, alloc={rollupAlloc / 1024.0:N1} KB, latency={rollupElapsed.TotalMilliseconds:N1} ms");

        ListeningStatsRollupTests.AssertStatsEqual(legacyStats, rollupStats);

        Assert.True(
            rollupCounter.TotalRowsRead < legacyCounter.TotalRowsRead / 3,
            $"Expected >3x row reduction: legacy={legacyCounter.TotalRowsRead}, rollups={rollupCounter.TotalRowsRead}");
        // Allocations and latency are printed only: both are process-wide, so tests running in
        // parallel move them.
    }

    private static async Task BulkSeedAsync(
        PostgresTestDatabase database,
        Guid userId,
        DateTime nowUtc,
        int playCount,
        int skipCount,
        int distinctSongs,
        int spanDays)
    {
        string[] artistPool =
        [
            "Drake feat. Future",
            "Daft Punk",
            "Kendrick Lamar feat. SZA",
            "Radiohead",
            "Tame Impala",
            "Frank Ocean",
            "Billie Eilish",
            "The Weeknd & Playboi Carti",
            "Fred again.. & Baby Keem",
            "Tyler, The Creator feat. Kali Uchis",
            "Kanye West",
            "Charli XCX",
            "Beyonce",
            "SZA",
            "Travis Scott feat. Young Thug",
        ];
        string[] genrePool =
        [
            "Hip Hop; Rap",
            "Electronic; House",
            "Alternative; Indie Rock",
            "R&B; Soul",
            "Pop; Synthpop",
            "Rap; Trap",
            "Jazz; Funk",
            "Ambient; Downtempo",
        ];
        // Realistic active listening hours (commute, midday, evening, occasional late-night)
        int[] activeHours = [8, 9, 12, 13, 17, 18, 19, 20, 21, 1];

        await using var db = database.NewContext();
        var conn = (NpgsqlConnection)db.Database.GetDbConnection();
        await conn.OpenAsync();

        var rng = new Random(42);
        var startDate = nowUtc.Date.AddDays(-spanDays);

        await using (var writer = await conn.BeginBinaryImportAsync(
            """COPY "ListeningEvents" ("UserId", "SongId", "PlayedAtUtc", "Title", "Artist", "AlbumArtist", "Album", "Genre", "DurationSeconds") FROM STDIN (FORMAT BINARY)"""))
        {
            for (var i = 0; i < playCount; i++)
            {
                // Skewed distribution so top tracks and repeated days have clear winners
                var songId = i % 5 == 0 ? 1 + (i % Math.Min(25, distinctSongs)) : 1 + rng.Next(distinctSongs);
                var artist = artistPool[songId % artistPool.Length];
                var album = $"Album {songId % 200}";
                var genre = genrePool[songId % genrePool.Length];
                var dayOffset = rng.Next(spanDays);
                var hour = activeHours[rng.Next(activeHours.Length)];
                var playedAt = startDate.AddDays(dayOffset).AddHours(hour).AddSeconds(rng.Next(3600));
                var duration = 150 + (songId % 180);

                await writer.StartRowAsync();
                await writer.WriteAsync(userId, NpgsqlDbType.Uuid);
                await writer.WriteAsync(songId, NpgsqlDbType.Integer);
                await writer.WriteAsync(playedAt, NpgsqlDbType.TimestampTz);
                await writer.WriteAsync($"Song {songId}", NpgsqlDbType.Text);
                await writer.WriteAsync(artist, NpgsqlDbType.Text);
                await writer.WriteNullAsync();
                await writer.WriteAsync(album, NpgsqlDbType.Text);
                await writer.WriteAsync(genre, NpgsqlDbType.Text);
                await writer.WriteAsync(duration, NpgsqlDbType.Integer);
            }

            await writer.CompleteAsync();
        }

        await using (var writer = await conn.BeginBinaryImportAsync(
            """COPY "SongSkips" ("UserId", "ClientId", "SongId", "SkippedAtUtc", "PositionSeconds", "Source", "Title", "Artist", "AlbumArtist", "Album", "Genre", "DurationSeconds") FROM STDIN (FORMAT BINARY)"""))
        {
            for (var i = 0; i < skipCount; i++)
            {
                var songId = i % 4 == 0 ? 1 + (i % Math.Min(20, distinctSongs)) : 1 + rng.Next(distinctSongs);
                var artist = artistPool[songId % artistPool.Length];
                var album = $"Album {songId % 200}";
                var genre = genrePool[songId % genrePool.Length];
                var dayOffset = rng.Next(spanDays);
                var hour = activeHours[rng.Next(activeHours.Length)];
                var skippedAt = startDate.AddDays(dayOffset).AddHours(hour).AddSeconds(rng.Next(3600));
                var duration = 150 + (songId % 180);

                await writer.StartRowAsync();
                await writer.WriteAsync(userId, NpgsqlDbType.Uuid);
                await writer.WriteAsync(Guid.NewGuid(), NpgsqlDbType.Uuid);
                await writer.WriteAsync(songId, NpgsqlDbType.Integer);
                await writer.WriteAsync(skippedAt, NpgsqlDbType.TimestampTz);
                if (i % 10 == 0)
                    await writer.WriteNullAsync();
                else
                    await writer.WriteAsync(Math.Round(rng.NextDouble() * 45.0, 2), NpgsqlDbType.Double);
                await writer.WriteAsync(0, NpgsqlDbType.Integer);
                await writer.WriteAsync($"Song {songId}", NpgsqlDbType.Text);
                await writer.WriteAsync(artist, NpgsqlDbType.Text);
                await writer.WriteNullAsync();
                await writer.WriteAsync(album, NpgsqlDbType.Text);
                await writer.WriteAsync(genre, NpgsqlDbType.Text);
                await writer.WriteAsync(duration, NpgsqlDbType.Integer);
            }

            await writer.CompleteAsync();
        }
    }

    [PostgresFact]
    public async Task A_play_recorded_while_the_stats_are_read_does_not_split_the_response()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var now = ListeningStatsRollupTests.FixedNow;
        await BulkSeedAsync(database, TestUsers.OwnerId, now, playCount: 50, skipCount: 0, distinctSongs: 5, spanDays: 5);

        var recorder = new PlayBetweenQueriesInterceptor(database);
        await using var db = database.NewContextFor(Admin, recorder);

        var stats = Assert.IsType<Ok<ListeningStats>>(
            await ListeningEndpoints.GetStatsAt(db, now, CancellationToken.None, "all")).Value!;

        Assert.True(recorder.Recorded > 1);
        Assert.Equal(50, stats.Totals.Streams);
        Assert.Equal(50, stats.Clock.Sum());
    }

    /// <summary>Records one more play in another connection after every query the endpoint runs.</summary>
    private sealed class PlayBetweenQueriesInterceptor(PostgresTestDatabase database) : DbCommandInterceptor
    {
        public int Recorded { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            await using var other = database.NewContext();
            var play = await other.ListeningEvents.IgnoreQueryFilters().AsNoTracking().FirstAsync(cancellationToken);
            play.Id = 0;
            other.ListeningEvents.Add(play);
            await other.SaveChangesAsync(cancellationToken);
            Recorded++;
            return result;
        }
    }

    private sealed class RowCountingInterceptor : DbCommandInterceptor
    {
        public int CommandCount { get; private set; }
        public long TotalRowsRead => _totalRowsRead;
        private long _totalRowsRead;

        public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
        {
            CommandCount++;
            return new CountingDataReader(result, () => Interlocked.Increment(ref _totalRowsRead));
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            CommandCount++;
            return ValueTask.FromResult<DbDataReader>(
                new CountingDataReader(result, () => Interlocked.Increment(ref _totalRowsRead)));
        }

        private sealed class CountingDataReader(DbDataReader inner, Action onRow) : DbDataReader
        {
            public override bool Read()
            {
                var ok = inner.Read();
                if (ok) onRow();
                return ok;
            }

            public override async Task<bool> ReadAsync(CancellationToken cancellationToken)
            {
                var ok = await inner.ReadAsync(cancellationToken);
                if (ok) onRow();
                return ok;
            }

            public override int FieldCount => inner.FieldCount;
            public override int RecordsAffected => inner.RecordsAffected;
            public override bool HasRows => inner.HasRows;
            public override bool IsClosed => inner.IsClosed;
            public override int Depth => inner.Depth;
            public override object this[int ordinal] => inner[ordinal];
            public override object this[string name] => inner[name];
            public override bool GetBoolean(int ordinal) => inner.GetBoolean(ordinal);
            public override byte GetByte(int ordinal) => inner.GetByte(ordinal);
            public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) =>
                inner.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);
            public override char GetChar(int ordinal) => inner.GetChar(ordinal);
            public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) =>
                inner.GetChars(ordinal, dataOffset, buffer, bufferOffset, length);
            public override string GetDataTypeName(int ordinal) => inner.GetDataTypeName(ordinal);
            public override DateTime GetDateTime(int ordinal) => inner.GetDateTime(ordinal);
            public override decimal GetDecimal(int ordinal) => inner.GetDecimal(ordinal);
            public override double GetDouble(int ordinal) => inner.GetDouble(ordinal);
            public override IEnumerator GetEnumerator() => inner.GetEnumerator();
            public override Type GetFieldType(int ordinal) => inner.GetFieldType(ordinal);
            public override float GetFloat(int ordinal) => inner.GetFloat(ordinal);
            public override Guid GetGuid(int ordinal) => inner.GetGuid(ordinal);
            public override short GetInt16(int ordinal) => inner.GetInt16(ordinal);
            public override int GetInt32(int ordinal) => inner.GetInt32(ordinal);
            public override long GetInt64(int ordinal) => inner.GetInt64(ordinal);
            public override string GetName(int ordinal) => inner.GetName(ordinal);
            public override int GetOrdinal(string name) => inner.GetOrdinal(name);
            public override string GetString(int ordinal) => inner.GetString(ordinal);
            public override object GetValue(int ordinal) => inner.GetValue(ordinal);
            public override int GetValues(object[] values) => inner.GetValues(values);
            public override bool IsDBNull(int ordinal) => inner.IsDBNull(ordinal);
            public override Task<bool> IsDBNullAsync(int ordinal, CancellationToken cancellationToken) =>
                inner.IsDBNullAsync(ordinal, cancellationToken);
            public override T GetFieldValue<T>(int ordinal) => inner.GetFieldValue<T>(ordinal);
            public override Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken cancellationToken) =>
                inner.GetFieldValueAsync<T>(ordinal, cancellationToken);
            public override bool NextResult() => inner.NextResult();
            public override Task<bool> NextResultAsync(CancellationToken cancellationToken) =>
                inner.NextResultAsync(cancellationToken);
            public override void Close() => inner.Close();
            public override Task CloseAsync() => inner.CloseAsync();
            protected override void Dispose(bool disposing)
            {
                if (disposing) inner.Dispose();
                base.Dispose(disposing);
            }
            public override async ValueTask DisposeAsync()
            {
                await inner.DisposeAsync();
                await base.DisposeAsync();
            }
        }
    }
}
