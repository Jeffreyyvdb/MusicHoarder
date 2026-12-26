using System.Collections;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Listening;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;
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
        await SeedAsync(database, now, plays: 5_000, skips: 500, songs: 40, days: 60);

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

    /// <summary>Plays and skips spread over the songs, the days and four hours of the evening.</summary>
    private static async Task SeedAsync(PostgresTestDatabase database, DateTime now, int plays, int skips, int songs, int days)
    {
        await using var db = database.NewContext();
        DateTime At(int i) => now.Date.AddDays(-1 - (i % days)).AddHours(17 + (i / days % 4));
        SongTags Tags(int i) => new($"Song {i % songs}", $"Artist {i % 7}", null, $"Album {i % songs}", "Pop; Rock", 200);
        db.ListeningEvents.AddRange(Enumerable.Range(0, plays).Select(i => ListeningEvent.From(TestUsers.OwnerId, 1 + (i % songs), Tags(i), At(i))));
        db.SongSkips.AddRange(Enumerable.Range(0, skips).Select(i =>
            SongSkip.From(TestUsers.OwnerId, Guid.NewGuid(), 1 + (i % songs), Tags(i), At(i), i % 45, default)));
        await db.SaveChangesAsync();
    }
    [PostgresFact]
    public async Task A_play_recorded_while_the_stats_are_read_does_not_split_the_response()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var now = ListeningStatsRollupTests.FixedNow;
        await SeedAsync(database, now, plays: 50, skips: 0, songs: 5, days: 5);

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
