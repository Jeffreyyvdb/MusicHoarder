using System.Data.Common;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Listening;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Listening;

public sealed class ListeningStatsPostgresTests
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

        Assert.Equal(5_000, stats.Totals.Streams);
        Assert.Equal(500, stats.Skips.Total);
        // Raw materialization would read > 5,500 rows (plus 50 recent). SQL rollups scale with
        // distinct songs (40) + active day-hour buckets + top-10 skip positions + recent (50).
        Assert.True(counter.TotalRowsRead > 0, "the reader hook never fired");
        Assert.True(
            counter.TotalRowsRead < 1_000,
            $"Expected bounded rows read (< 1,000) for 5,500 raw events, but read {counter.TotalRowsRead} rows.");
    }

    [PostgresFact]
    public async Task GetStats_executes_at_most_two_sql_statements_when_plays_and_skips_exist()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var now = ListeningStatsRollupTests.FixedNow;
        await SeedAsync(database, now, plays: 5_000, skips: 500, songs: 40, days: 60);

        var counter = new RowCountingInterceptor();
        await using var db = database.NewContextFor(Admin, counter);

        var stats = Assert.IsType<Ok<ListeningStats>>(
            await ListeningEndpoints.GetStatsAt(db, now, CancellationToken.None, "all", 120)).Value!;

        Assert.Equal(5_000, stats.Totals.Streams);
        Assert.Equal(500, stats.Skips.Total);
        Assert.InRange(counter.CommandCount, 1, 2);
        Assert.True(counter.TotalRowsRead > 0, "the reader hook never fired");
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
        public int CommandCount => _commandCount;
        public long TotalRowsRead => _totalRowsRead;
        private int _commandCount;
        private long _totalRowsRead;

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _commandCount);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult> DataReaderClosingAsync(
            DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            Interlocked.Add(ref _totalRowsRead, eventData.ReadCount);
            return ValueTask.FromResult(result);
        }
    }
}
