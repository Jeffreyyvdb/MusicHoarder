using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.History;
using MusicHoarder.Api.History.Sources;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using Npgsql;

namespace MusicHoarder.Api.Tests.Persistence;

public class HistoryFeedIndexPostgresTests
{
    private static readonly CurrentUser Owner = new(WellKnownUsers.OwnerId, "owner@test", UserRole.Admin, "Owner");
    private static readonly CurrentUser OtherUser = new(Guid.Parse("22222222-2222-2222-2222-222222222222"), "other@test", UserRole.Admin, "Other");
    private static readonly DateTime Now = new(2026, 8, 26, 12, 0, 0, DateTimeKind.Utc);

    [PostgresFact]
    public Task ReapplyingHistoryFeedIndexes_RebuildsAnInvalidIndexLeftByAFailedConcurrentBuild() =>
        ReapplyingRebuildsAnInvalidIndex(
            "20261208134959_AddSongQualityGradeDismissedAtUtc", "20261208162748_AddHistoryFeedIndexes",
            "IX_Songs_OwnerUserId_EnrichedAtUtc");

    [PostgresFact]
    public Task ReapplyingDashboardActivityIndexes_RebuildsAnInvalidIndexLeftByAFailedConcurrentBuild() =>
        ReapplyingRebuildsAnInvalidIndex(
            "20261211215944_AddProvenanceLookupIndexes", "20261212184356_AddDashboardActivityIndexes", "IX_Songs_Activity_InLibrary");

    [PostgresFact]
    public Task ReapplyingRunAndProviderAttemptIndexes_RebuildsAnInvalidIndexLeftByAFailedConcurrentBuild() =>
        ReapplyingRebuildsAnInvalidIndex(
            "20261223224410_AddUpgradeRequestGoal", "20261223231900_AddRunAndProviderAttemptIndexes",
            "IX_SongProviderAttempts_AttemptedAtUtc_SongId");

    private static async Task ReapplyingRebuildsAnInvalidIndex(string before, string migration, string index)
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedLargeCatalogAsync(pg, songCount: 2);

        await using var db = pg.NewContext();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(before);

        // A failed unique build leaves the same invalid catalog entry as an interrupted build.
#pragma warning disable EF1002 // An index name cannot be a parameter, and this one is a constant above.
        var failure = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(
            $"""CREATE UNIQUE INDEX CONCURRENTLY "{index}" ON "Songs" ((1));"""));
#pragma warning restore EF1002
        Assert.Equal(PostgresErrorCodes.UniqueViolation, failure.SqlState);
        Assert.False(await IsIndexValidAsync(db, index));

        await migrator.MigrateAsync(migration);

        Assert.True(await IsIndexValidAsync(db, index));

        static Task<bool> IsIndexValidAsync(MusicHoarderDbContext db, string index) =>
            db.Database.SqlQuery<bool>($"""
                SELECT indisvalid AS "Value"
                FROM pg_index
                WHERE indexrelid = {'"' + index + '"'}::regclass
                """).SingleAsync();
    }

    [PostgresFact]
    public async Task SongsHistoryQueries_UseIndexScansInsteadOfSequentialScans()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedLargeCatalogAsync(pg, songCount: 3000);

        var window = new ActivityWindow(Now.AddDays(-30), Now.AddDays(1), HistoryEndpoints.MaxRowsPerSource);
        var interceptor = new SqlCaptureInterceptor();

        await using (var db = pg.NewContextFor(Owner, interceptor))
        {
            await new EnrichmentActivitySource(db).CollectAsync(window, default);
            await new LyricsActivitySource(db).CollectAsync(window, default);
            await new LibraryWriteActivitySource(db).CollectAsync(window, default);
            await new ListeningActivitySource(db).CollectAsync(window, default);
        }

        // The 4 sources issue 9 timestamp queries against "Songs":
        // Enrichment (2): EnrichedAtUtc, ManuallyApprovedAtUtc
        // Lyrics (4): LyricsLastAttemptedAtUtc, LyricsSyncCheckedAtUtc, TranscribedAtUtc, LyricsTranslatedAtUtc
        // LibraryWrite (2): LibraryBuiltAtUtc, LibraryBuildLastAttemptedAtUtc
        // Listening (1): LikedAtUtc
        var songQueries = interceptor.Captured
            .Where(q => q.Sql.Contains("FROM \"Songs\"", StringComparison.Ordinal)
                && !q.Sql.Contains("= ANY (", StringComparison.Ordinal))
            .ToList();

        Assert.Equal(9, songQueries.Count);

        await using var explainDb = pg.NewContext();
        await explainDb.Database.OpenConnectionAsync();
        var conn = explainDb.Database.GetDbConnection();

        foreach (var captured in songQueries)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "EXPLAIN (FORMAT JSON) " + captured.Sql;
            foreach (var (name, value) in captured.Parameters)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = name;
                p.Value = value ?? DBNull.Value;
                cmd.Parameters.Add(p);
            }

            var json = (string)(await cmd.ExecuteScalarAsync())!;
            var nodeTypes = CollectPlanNodeTypes(json);

            Assert.DoesNotContain("Seq Scan", nodeTypes);
            Assert.Contains(nodeTypes, t => t is "Index Scan" or "Index Only Scan" or "Bitmap Index Scan");
        }
    }

    [PostgresFact]
    public async Task RunHistory_ReadsOnlyTheRunsThatChangedSomething()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await using (var seed = pg.NewContext())
        {
            for (var i = 0; i < 4000; i++)
            {
                seed.IngestRuns.Add(new IngestRun
                {
                    Id = Guid.NewGuid(),
                    OwnerUserId = Owner.Id,
                    StartedAtUtc = Now.AddMinutes(-5 * i),
                    SourcePath = "/src",
                    DestinationPath = "/dst",
                    Status = i % 400 == 1 ? IngestRunStatus.Failed : IngestRunStatus.Completed,
                    NewTracks = i % 400 == 2 ? 3 : 0,
                });
            }
            await seed.SaveChangesAsync();
            await seed.Database.ExecuteSqlRawAsync("ANALYZE \"IngestRuns\";");
        }

        var interceptor = new SqlCaptureInterceptor();
        await using (var db = pg.NewContextFor(Owner, interceptor))
        {
            var summaries = await new PipelineActivitySource(db).CollectAsync(
                new ActivityWindow(Now.AddDays(-30), Now.AddDays(1), HistoryEndpoints.MaxRowsPerSource), default);
            Assert.Equal(20, summaries.Count);
        }

        var runs = Assert.Single(interceptor.Captured, q => q.Sql.Contains("FROM \"IngestRuns\"", StringComparison.Ordinal));
        Assert.Contains("IX_IngestRuns_ReportsAChange", await ExplainAsync(pg, runs), StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task ProviderAttemptFigures_DoNotScanEveryAttempt()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedLargeCatalogAsync(pg, songCount: 3000);
        await using (var seed = pg.NewContext())
        {
            var songIds = await seed.Songs.Select(s => s.Id).ToListAsync();
            foreach (var (songId, i) in songIds.Select((id, i) => (id, i)))
            {
                foreach (var provider in new[] { EnrichmentProvider.AcoustID, EnrichmentProvider.SpotifyAPI })
                {
                    seed.SongProviderAttempts.Add(new SongProviderAttempt
                    {
                        SongId = songId,
                        Provider = provider,
                        Status = ProviderAttemptStatus.NoMatch,
                        AttemptedAtUtc = i < 20 ? Now.AddHours(-1) : Now.AddDays(-90),
                        NextRetryAfterUtc = i < 20 ? Now.AddMinutes(-1) : Now.AddDays(30),
                    });
                }
            }
            await seed.SaveChangesAsync();
            await seed.Database.ExecuteSqlRawAsync("ANALYZE \"SongProviderAttempts\";");
        }

        var interceptor = new SqlCaptureInterceptor();
        await using (var db = pg.NewContextFor(Owner, interceptor))
        {
            var since = Now.AddDays(-14);
            Assert.Equal(32, await db.SongProviderAttempts.CountAsync(a => a.AttemptedAtUtc >= since));
            Assert.Equal(32, await db.SongProviderAttempts
                .WhereRetryableProviderAttempts(Now, [EnrichmentProvider.AcoustID, EnrichmentProvider.SpotifyAPI])
                .CountAsync());
        }

        Assert.Equal(2, interceptor.Captured.Count);
        Assert.Contains("IX_SongProviderAttempts_AttemptedAtUtc_SongId", await ExplainAsync(pg, interceptor.Captured[0]), StringComparison.Ordinal);
        Assert.Contains("IX_SongProviderAttempts_NextRetryAfterUtc", await ExplainAsync(pg, interceptor.Captured[1]), StringComparison.Ordinal);
    }

    private static async Task<string> ExplainAsync(PostgresTestDatabase pg, CapturedQuery captured)
    {
        await using var db = pg.NewContext();
        await db.Database.OpenConnectionAsync();
        await using var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = "EXPLAIN (FORMAT JSON) " + captured.Sql;
        foreach (var (name, value) in captured.Parameters)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    [PostgresFact]
    public async Task LoadWriteEventsAsync_SkipsSongsTitleQueryWhenNoSongIds()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        var window = new ActivityWindow(Now.AddDays(-30), Now.AddDays(1), HistoryEndpoints.MaxRowsPerSource);
        var interceptor = new SqlCaptureInterceptor();

        // Case 1: No write events at all.
        await using (var db = pg.NewContextFor(Owner, interceptor))
        {
            var (events, titles) = await LibraryWriteRollUp.LoadWriteEventsAsync(db, window, default);
            Assert.Empty(events);
            Assert.Empty(titles);
        }
        Assert.DoesNotContain(interceptor.Captured, q => q.Sql.Contains("FROM \"Songs\"", StringComparison.Ordinal));

        // Case 2: Only cover write events (SongId is null).
        await using (var seed = pg.NewContext())
        {
            seed.LibraryWriteEvents.Add(new LibraryWriteEvent
            {
                OwnerUserId = Owner.Id,
                SongId = null,
                Kind = LibraryWriteEventKind.AlbumCoverWritten,
                WrittenAtUtc = Now.AddHours(-1),
                AlbumFolder = "/dest/Artist/Album",
                Album = "Album",
                AlbumArtist = "Artist",
                FieldName = "Cover",
                NewValue = "fetched:spotify",
            });
            await seed.SaveChangesAsync();
        }

        interceptor.Captured.Clear();
        await using (var db = pg.NewContextFor(Owner, interceptor))
        {
            var (events, titles) = await LibraryWriteRollUp.LoadWriteEventsAsync(db, window, default);
            Assert.Single(events);
            Assert.Empty(titles);
        }
        Assert.DoesNotContain(interceptor.Captured, q => q.Sql.Contains("FROM \"Songs\"", StringComparison.Ordinal));
    }

    [PostgresFact]
    public async Task GetHistory_ParallelExecutionMatchesSequentialOutputOnPostgres()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedLargeCatalogAsync(pg, songCount: 1500);

        await using var db = pg.NewContextFor(Owner);
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseNpgsql(db.Database.GetConnectionString()!)
            .Options;
        var factory = new ScopedMusicHoarderDbContextFactory(options, new TestCurrentUserAccessor(Owner));
        var dedup = new DedupActionHistoryService(db, NullLogger<DedupActionHistoryService>.Instance);

        IActivitySource[] sources =
        [
            new LibraryWriteActivitySource(db),
            new AcquisitionActivitySource(db),
            new EnrichmentActivitySource(db),
            new LyricsActivitySource(db),
            new MusicVideoActivitySource(db),
            new ArtworkActivitySource(db),
            new ListeningActivitySource(db),
            new SyncActivitySource(db),
            new CurationActivitySource(db, dedup),
            new PipelineActivitySource(db),
            new FollowedArtistActivitySource(db),
        ];

        var from = Now.AddDays(-30);
        var to = Now.AddDays(1);

        var seqResult = (HistoryFeedResponse)((IValueHttpResult)await HistoryEndpoints.GetHistory(
            factory, sources, from, to, null, null, null, null, null, 50, default, maxConcurrency: 1)).Value!;
        var parResult = (HistoryFeedResponse)((IValueHttpResult)await HistoryEndpoints.GetHistory(
            factory, sources, from, to, null, null, null, null, null, 50, default,
            maxConcurrency: HistoryEndpoints.DefaultMaxSourceConcurrency)).Value!;

        Assert.Equal(seqResult.TotalEventsInWindow, parResult.TotalEventsInWindow);
        Assert.Equal(seqResult.NextCursor, parResult.NextCursor);
        Assert.Equal(seqResult.CategoryCounts, parResult.CategoryCounts);
        Assert.Equal(seqResult.Summaries.Select(s => s.Id), parResult.Summaries.Select(s => s.Id));

        // Verify a warm timing comparison runs cleanly.
        var swSeq = Stopwatch.StartNew();
        for (var i = 0; i < 3; i++)
            await HistoryEndpoints.GetHistory(factory, sources, from, to, null, null, null, null, null, 50, default, maxConcurrency: 1);
        swSeq.Stop();

        var swPar = Stopwatch.StartNew();
        for (var i = 0; i < 3; i++)
            await HistoryEndpoints.GetHistory(factory, sources, from, to, null, null, null, null, null, 50, default,
                maxConcurrency: HistoryEndpoints.DefaultMaxSourceConcurrency);
        swPar.Stop();

        Assert.True(swPar.ElapsedMilliseconds >= 0 && swSeq.ElapsedMilliseconds >= 0);
    }

    private static async Task SeedLargeCatalogAsync(PostgresTestDatabase pg, int songCount)
    {
        await using var db = pg.NewContext();
        var songs = new List<SongMetadata>(songCount);
        for (var i = 0; i < songCount; i++)
        {
            var isRecent = i < 25;
            var ownerId = i % 5 == 0 ? OtherUser.Id : Owner.Id;
            var oldTime = Now.AddDays(-180 - (i % 300));
            var recentTime = Now.AddHours(-1 - (i % 48));
            var stamp = isRecent ? recentTime : oldTime;

            songs.Add(new SongMetadata
            {
                OwnerUserId = ownerId,
                SourcePath = $"/src/{ownerId:N}/{i}.mp3",
                FileName = $"{i}.mp3",
                Extension = ".mp3",
                FileSizeBytes = 1000,
                LastModifiedUtc = stamp,
                IndexedAtUtc = stamp,
                Title = $"Track {i}",
                Artist = $"Artist {i % 50}",
                Album = $"Album {i % 100}",
                AlbumArtist = $"Artist {i % 50}",
                AcquiredAtUtc = i % 3 == 0 ? stamp : null,
                EnrichmentStatus = EnrichmentStatus.Matched,
                EnrichedAtUtc = i % 2 == 0 ? stamp : null,
                ManuallyApprovedAtUtc = i % 10 == 0 ? stamp : null,
                LyricsStatus = LyricsStatus.Fetched,
                LyricsLastAttemptedAtUtc = i % 2 == 0 ? stamp : null,
                LyricsSyncStatus = i % 15 == 0 ? LyricsSyncStatus.Corrected : default,
                LyricsSyncCheckedAtUtc = i % 15 == 0 ? stamp : null,
                TranscriptionStatus = i % 20 == 0 ? TranscriptionStatus.Completed : default,
                TranscribedAtUtc = i % 20 == 0 ? stamp : null,
                TranscribedSyncedLyrics = i % 20 == 0 ? "[00:01.00] hi" : null,
                LyricsTranslationStatus = i % 25 == 0 ? LyricsTranslationStatus.Completed : default,
                LyricsTranslatedAtUtc = i % 25 == 0 ? stamp : null,
                LibraryBuiltAtUtc = i % 2 == 0 ? stamp : null,
                LibraryBuildStatus = i % 30 == 0 ? LibraryBuildStatus.Failed : LibraryBuildStatus.Done,
                LibraryBuildLastAttemptedAtUtc = i % 30 == 0 ? stamp : null,
                LikedAtUtc = i % 8 == 0 ? stamp : null,
            });
        }

        db.Songs.AddRange(songs);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("ANALYZE \"Songs\";");
    }

    private static List<string> CollectPlanNodeTypes(string explainJson)
    {
        var result = new List<string>();
        using var doc = JsonDocument.Parse(explainJson);
        foreach (var root in doc.RootElement.EnumerateArray())
        {
            if (root.TryGetProperty("Plan", out var plan))
                Walk(plan, result);
        }
        return result;

        static void Walk(JsonElement node, List<string> acc)
        {
            if (node.TryGetProperty("Node Type", out var typeProp) && typeProp.GetString() is { } t)
                acc.Add(t);
            if (node.TryGetProperty("Plans", out var children))
            {
                foreach (var child in children.EnumerateArray())
                    Walk(child, acc);
            }
        }
    }

    private sealed record CapturedQuery(string Sql, List<(string Name, object? Value)> Parameters);

    private sealed class SqlCaptureInterceptor : DbCommandInterceptor
    {
        public List<CapturedQuery> Captured { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var parameters = new List<(string, object?)>();
            foreach (DbParameter p in command.Parameters)
                parameters.Add((p.ParameterName, p.Value));
            Captured.Add(new CapturedQuery(command.CommandText, parameters));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
