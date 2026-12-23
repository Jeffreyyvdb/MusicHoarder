using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.BackgroundWork.Insights;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Quality;
using MusicHoarder.Api.Settings;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Persistence;

public class QualityAggregationPostgresTests
{
    private static readonly CurrentUser Owner = new(WellKnownUsers.OwnerId, "owner@test", UserRole.Admin, "Owner");
    private static readonly CurrentUser OtherUser = new(Guid.Parse("33333333-3333-3333-3333-333333333333"), "other@test", UserRole.Admin, "Other");
    private static readonly DateTime Now = new(2026, 6, 15, 14, 30, 0, DateTimeKind.Utc);
    private const string CurrentModel = "openai/gpt-4o-mini";
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [PostgresFact]
    public async Task GetOverview_AndGetDirectories_MatchInMemoryPayload_AcrossEdgeCases()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedOverviewParityAsync(pg);

        var inMemOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
        await using (var seedMem = new MusicHoarderDbContext(inMemOptions))
            await SeedOverviewParityAsync(seedMem);

        var opts = Opts();

        // Owner-scoped parity for GetOverview.
        JsonObject pgOverview, memOverview;
        await using (var pgDb = pg.NewContextFor(Owner))
            pgOverview = ToJsonObject(await QualityEndpoints.GetOverview(pgDb, opts, CancellationToken.None));
        await using (var memDb = new MusicHoarderDbContext(inMemOptions, new TestCurrentUserAccessor(Owner)))
            memOverview = ToJsonObject(await QualityEndpoints.GetOverview(memDb, opts, CancellationToken.None));

        Assert.Equal(memOverview.ToJsonString(WebJson), pgOverview.ToJsonString(WebJson));

        // Owner-scoped parity for GetDirectories.
        JsonObject pgDirs, memDirs;
        await using (var pgDb = pg.NewContextFor(Owner))
            pgDirs = ToJsonObject(await QualityEndpoints.GetDirectories(pgDb, CancellationToken.None));
        await using (var memDb = new MusicHoarderDbContext(inMemOptions, new TestCurrentUserAccessor(Owner)))
            memDirs = ToJsonObject(await QualityEndpoints.GetDirectories(memDb, CancellationToken.None));

        Assert.Equal(memDirs.ToJsonString(WebJson), pgDirs.ToJsonString(WebJson));

        // Multi-tenant isolation: OtherUser sees only their own single graded song/directory.
        JsonObject otherPgOverview, otherMemOverview, otherPgDirs, otherMemDirs;
        await using (var pgDb = pg.NewContextFor(OtherUser))
        {
            otherPgOverview = ToJsonObject(await QualityEndpoints.GetOverview(pgDb, opts, CancellationToken.None));
            otherPgDirs = ToJsonObject(await QualityEndpoints.GetDirectories(pgDb, CancellationToken.None));
        }
        await using (var memDb = new MusicHoarderDbContext(inMemOptions, new TestCurrentUserAccessor(OtherUser)))
        {
            otherMemOverview = ToJsonObject(await QualityEndpoints.GetOverview(memDb, opts, CancellationToken.None));
            otherMemDirs = ToJsonObject(await QualityEndpoints.GetDirectories(memDb, CancellationToken.None));
        }

        Assert.Equal(otherMemOverview.ToJsonString(WebJson), otherPgOverview.ToJsonString(WebJson));
        Assert.Equal(otherMemDirs.ToJsonString(WebJson), otherPgDirs.ToJsonString(WebJson));
        Assert.Equal(1, otherPgOverview["library"]!["graded"]!.GetValue<int>());
        Assert.Equal("/foreign/dir", otherPgDirs["directories"]![0]!["directory"]!.GetValue<string>());
    }

    [PostgresFact]
    public async Task GetOverview_Cached_ShowsEveryChangeAtOnce_AndIsKeptPerAccount()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedOverviewParityAsync(pg);
        var cache = new QualityOverviewCache(TimeProvider.System);

        async Task<string> Read(CurrentUser user, bool cached)
        {
            await using var db = pg.NewContextFor(user);
            return ToJsonObject(await QualityEndpoints.GetOverview(
                db, Opts(), CancellationToken.None, dbFactory: null,
                cached ? cache : null, new TestCurrentUserAccessor(user))).ToJsonString(WebJson);
        }

        await Read(Owner, cached: true);
        await Read(OtherUser, cached: true);
        var before = await Read(Owner, cached: true);
        Assert.Equal(await Read(Owner, cached: false), before);
        Assert.Equal(await Read(OtherUser, cached: false), await Read(OtherUser, cached: true));

        Func<MusicHoarderDbContext, Task<int>>[] writes =
        [
            db => db.SongQualityGrades.Where(g => g.DismissedAtUtc == null
                    && (g.Verdict == SongQualityVerdict.Wrong || g.Verdict == SongQualityVerdict.Questionable))
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.DismissedAtUtc, Now)),
            db => db.SongQualityGrades.ExecuteUpdateAsync(s => s.SetProperty(g => g.Score, 42)),
            db => db.Songs.ExecuteUpdateAsync(s => s.SetProperty(x => x.SourcePath, x => "/moved" + x.SourcePath)),
            db => db.Songs.ExecuteUpdateAsync(s => s.SetProperty(x => x.DeletedAtUtc, Now)),
        ];
        foreach (var write in writes)
        {
            await using (var db = pg.NewContextFor(Owner))
                Assert.True(await write(db) > 0);
            var after = await Read(Owner, cached: true);
            Assert.NotEqual(before, after);
            Assert.Equal(await Read(Owner, cached: false), after);
            before = after;
        }
    }

    [PostgresFact]
    public async Task GetOverview_Cached_ReadsNoGradesAgainWhileNothingChanged()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedOverviewParityAsync(pg);
        var clock = new MutableClock(Now);
        var cache = new QualityOverviewCache(clock);

        async Task<List<string>> Statements()
        {
            var log = new SqlLog();
            await using var db = pg.NewContextFor(Owner, log);
            await QualityEndpoints.GetOverview(
                db, Opts(), CancellationToken.None, dbFactory: null, cache, new TestCurrentUserAccessor(Owner));
            return log.Statements;
        }

        // A single visit pays for the overview only; the stamp starts with the second request.
        var first = await Statements();
        Assert.Equal(3, first.Count);
        // The stamp does not see a write to a column on the ignore list, so the overview must not read one.
        var ignored = RowVersions.Songs.Version(RowVersions.List).Ignored;
        Assert.All(first, sql => Assert.DoesNotContain(ignored, c => sql.Contains($"\"{c}\"", StringComparison.Ordinal)));

        Assert.Equal(4, (await Statements()).Count);
        Assert.Single(await Statements());

        clock.Advance(QualityOverviewCache.PollingWindow + TimeSpan.FromSeconds(1));
        Assert.Equal(3, (await Statements()).Count);
    }

    private sealed class MutableClock(DateTime now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class SqlLog : DbCommandInterceptor
    {
        public List<string> Statements { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            Statements.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, ct);
        }
    }

    [PostgresFact]
    public async Task GetOverview_AndGetDirectories_Unscoped_MatchInMemoryPayload()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedOverviewParityAsync(pg);

        var inMemOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
        await using (var seedMem = new MusicHoarderDbContext(inMemOptions))
            await SeedOverviewParityAsync(seedMem);

        foreach (var model in new[] { CurrentModel, string.Empty })
        {
            var opts = Opts(model: model);

            JsonObject pgOverview, memOverview, pgDirs, memDirs;
            await using (var pgDb = pg.NewContext())
            {
                Assert.Null(pgDb.CurrentFilterUserId);
                pgOverview = ToJsonObject(await QualityEndpoints.GetOverview(pgDb, opts, CancellationToken.None));
                pgDirs = ToJsonObject(await QualityEndpoints.GetDirectories(pgDb, CancellationToken.None));
            }
            await using (var memDb = new MusicHoarderDbContext(inMemOptions))
            {
                Assert.Null(memDb.CurrentFilterUserId);
                memOverview = ToJsonObject(await QualityEndpoints.GetOverview(memDb, opts, CancellationToken.None));
                memDirs = ToJsonObject(await QualityEndpoints.GetDirectories(memDb, CancellationToken.None));
            }

            Assert.Equal(memOverview.ToJsonString(WebJson), pgOverview.ToJsonString(WebJson));
            Assert.Equal(memDirs.ToJsonString(WebJson), pgDirs.ToJsonString(WebJson));

            // Unscoped rollups include both Owner's and OtherUser's graded songs and directories.
            Assert.Equal(7, pgOverview["library"]!["graded"]!.GetValue<int>());
            var dirNames = pgDirs["directories"]!.AsArray()
                .Select(d => d!["directory"]!.GetValue<string>())
                .ToHashSet(StringComparer.Ordinal);
            Assert.Contains("/music/rock", dirNames);
            Assert.Contains("/foreign/dir", dirNames);
        }
    }

    [PostgresFact]
    public async Task GetOverview_CapsDirectoriesAt200_WhileGetDirectories_ReturnsAll()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await using (var db = pg.NewContext())
        {
            var songs = new List<SongMetadata>(210);
            for (var i = 0; i < 210; i++)
            {
                songs.Add(NewSong(Owner.Id, i + 1, $"/lib/dir_{i:D3}/track.mp3", EnrichmentStatus.Matched));
            }
            db.Songs.AddRange(songs);
            await db.SaveChangesAsync();

            var grades = songs.Select((s, i) => new SongQualityGrade
            {
                SongId = s.Id,
                OwnerUserId = Owner.Id,
                Score = 50 + (i % 50),
                Verdict = i < 5 ? SongQualityVerdict.Wrong : SongQualityVerdict.Good,
                EnrichmentStatusAtGrade = "Matched",
                PromptVersion = QualityGradingPrompt.Version,
                Model = CurrentModel,
                GradedAtUtc = Now.AddMinutes(-i),
            }).ToList();
            db.SongQualityGrades.AddRange(grades);
            await db.SaveChangesAsync();
        }

        await using var pgDb = pg.NewContextFor(Owner);
        var overview = ToJsonObject(await QualityEndpoints.GetOverview(pgDb, Opts(), CancellationToken.None));
        var directories = ToJsonObject(await QualityEndpoints.GetDirectories(pgDb, CancellationToken.None));

        Assert.Equal(200, overview["directories"]!.AsArray().Count);
        Assert.Equal(210, directories["directories"]!.AsArray().Count);
    }

    [PostgresFact]
    public async Task QualityGradingInsight_SummarizeAndDescribe_MatchInMemoryPayload_AcrossEdgeCases()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedInsightParityAsync(pg);

        var inMemOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
        await using (var seedMem = new MusicHoarderDbContext(inMemOptions))
            await SeedInsightParityAsync(seedMem);

        var opts = Opts(apiKey: "test-key");
        var settings = new FakeRuntimeSettings(enabled: true);
        var fakeTime = new FixedTimeProvider(Now);

        async Task<BackgroundJobSummaryDto> AssertParityAsync(CurrentUser? user, IOptionsMonitor<QualityGradingOptions>? customOpts = null)
        {
            var effectiveOpts = customOpts ?? opts;
            BackgroundJobSummaryDto pgSummary, memSummary;
            BackgroundJobDetailDto pgDetail, memDetail;

            await using (var pgDb = user is null ? pg.NewContext() : pg.NewContextFor(user))
            {
                var insight = new QualityGradingInsight(pgDb, effectiveOpts, settings, new BackgroundWorkStatus(fakeTime), fakeTime);
                pgSummary = await insight.SummarizeAsync(CancellationToken.None);
                pgDetail = await insight.DescribeAsync(CancellationToken.None);
            }

            await using (var memDb = user is null
                ? new MusicHoarderDbContext(inMemOptions)
                : new MusicHoarderDbContext(inMemOptions, new TestCurrentUserAccessor(user)))
            {
                var insight = new QualityGradingInsight(memDb, effectiveOpts, settings, new BackgroundWorkStatus(fakeTime), fakeTime);
                memSummary = await insight.SummarizeAsync(CancellationToken.None);
                memDetail = await insight.DescribeAsync(CancellationToken.None);
            }

            Assert.Equal(
                JsonSerializer.Serialize(memSummary, WebJson),
                JsonSerializer.Serialize(pgSummary, WebJson));
            Assert.Equal(
                JsonSerializer.Serialize(memDetail, WebJson),
                JsonSerializer.Serialize(pgDetail, WebJson));
            return pgSummary;
        }

        // Unscoped context (background / admin aggregate).
        var unscopedSummary = await AssertParityAsync(user: null);

        // Owner-scoped context: sees Owner's gradeable songs and excludes OtherUser's grades from activity/daily stats.
        var ownerSummary = await AssertParityAsync(user: Owner);
        Assert.Equal(10, ownerSummary.Headline.Of);
        Assert.Equal(unscopedSummary.Trend.Sum() - 1, ownerSummary.Trend.Sum());

        // OtherUser-scoped context: early-returns 0 gradeable songs while retaining OtherUser's own activity/daily stats.
        var otherSummary = await AssertParityAsync(user: OtherUser);
        Assert.Equal(0, otherSummary.Headline.Of);
        Assert.Equal(1, otherSummary.Trend.Sum());

        // Null currentModel: IS DISTINCT FROM @currentModel must bind typed text NULL cleanly.
        await AssertParityAsync(user: Owner, customOpts: Opts(model: null!, apiKey: "test-key"));
    }

    [PostgresFact]
    public async Task Regression_QueriesReturnBoundedRows_AndSkipRawResponseForNonBlankGrades()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        const int songCount = 150;
        const int directoryCount = 5;

        await using (var seed = pg.NewContext())
        {
            var songs = new List<SongMetadata>(songCount);
            for (var i = 0; i < songCount; i++)
            {
                var song = NewSong(Owner.Id, i + 1, $"/library/dir_{i % directoryCount}/song_{i}.mp3", EnrichmentStatus.Matched);
                song.EnrichedAtUtc = Now.AddDays(-10);
                songs.Add(song);
            }
            seed.Songs.AddRange(songs);
            await seed.SaveChangesAsync();

            var grades = new List<SongQualityGrade>(songCount);
            for (var i = 0; i < songCount; i++)
            {
                var isMaybeBlank = i < 2;
                grades.Add(new SongQualityGrade
                {
                    SongId = songs[i].Id,
                    OwnerUserId = Owner.Id,
                    Score = isMaybeBlank ? 0 : 20 + (i % 80),
                    Verdict = isMaybeBlank ? SongQualityVerdict.Ungradeable : (i % 5 == 0 ? SongQualityVerdict.Wrong : SongQualityVerdict.Good),
                    Summary = isMaybeBlank ? null : "Detailed summary",
                    RawResponseJson = isMaybeBlank ? "{}" : new string('x', 2048),
                    IssuesJson = i % 3 == 0 ? """[{"code":"artist_changed","severity":"high"}]""" : null,
                    EnrichmentStatusAtGrade = "Matched",
                    PromptVersion = QualityGradingPrompt.Version,
                    Model = CurrentModel,
                    GradedAtUtc = Now.AddDays(-(i % 3) - 1),
                });
            }
            seed.SongQualityGrades.AddRange(grades);
            await seed.SaveChangesAsync();
        }

        var opts = Opts(apiKey: "test-key");
        var settings = new FakeRuntimeSettings(enabled: true);
        var fakeTime = new FixedTimeProvider(Now);

        // 1. GetOverview must transfer bounded rows (1 count + 1 aggregate + 50 worst + 5 dirs = 57 << 150).
        var overviewTracker = new RowCountingCommandInterceptor();
        await using (var db = pg.NewContextFor(Owner, overviewTracker))
        {
            var res = await QualityEndpoints.GetOverview(db, opts, CancellationToken.None);
            Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)res).StatusCode);
        }
        Assert.True(overviewTracker.TotalRowsRead <= 60, $"GetOverview read {overviewTracker.TotalRowsRead} SQL rows; expected <= 60.");

        // 2. GetDirectories must transfer exactly 1 row per directory (5 << 150).
        var dirTracker = new RowCountingCommandInterceptor();
        await using (var db = pg.NewContextFor(Owner, dirTracker))
        {
            var res = await QualityEndpoints.GetDirectories(db, CancellationToken.None);
            Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)res).StatusCode);
        }
        Assert.Equal(directoryCount, dirTracker.TotalRowsRead);

        // 3. QualityGradingInsight.SummarizeAsync must transfer bounded rows, only fetch RawResponseJson for MaybeBlank (2 rows),
        //    and skip detail-only tables/histogram.
        var summaryTracker = new RowCountingCommandInterceptor();
        await using (var db = pg.NewContext(null, summaryTracker))
        {
            var insight = new QualityGradingInsight(db, opts, settings, new BackgroundWorkStatus(fakeTime), fakeTime);
            var summary = await insight.SummarizeAsync(CancellationToken.None);
            Assert.Equal(songCount - 2, summary.Headline.Value);
            Assert.Equal(songCount, summary.Headline.Of);
        }
        Assert.True(summaryTracker.TotalRowsRead <= 20, $"SummarizeAsync read {summaryTracker.TotalRowsRead} SQL rows; expected <= 20.");
        var rawResponseQueries = summaryTracker.Executed.Where(e => e.Sql.Contains("RawResponseJson", StringComparison.Ordinal)).ToList();
        Assert.Single(rawResponseQueries);
        Assert.Equal(2, rawResponseQueries[0].RowsRead);
        Assert.DoesNotContain(summaryTracker.Executed, e => e.Sql.Contains("CanonicalAlbums", StringComparison.Ordinal));
        Assert.DoesNotContain(summaryTracker.Executed, e => e.Sql.Contains("GraderComparisonRuns", StringComparison.Ordinal));
        Assert.DoesNotContain(summaryTracker.Executed, e => e.Sql.Contains("\"B0\"", StringComparison.Ordinal));

        // 4. QualityGradingInsight.DescribeAsync must transfer bounded rows and only fetch RawResponseJson for MaybeBlank (2 rows).
        var detailTracker = new RowCountingCommandInterceptor();
        await using (var db = pg.NewContext(null, detailTracker))
        {
            var insight = new QualityGradingInsight(db, opts, settings, new BackgroundWorkStatus(fakeTime), fakeTime);
            var detail = await insight.DescribeAsync(CancellationToken.None);
            Assert.Equal(songCount, detail.Summary.Headline.Of);
        }
        Assert.True(detailTracker.TotalRowsRead <= 35, $"DescribeAsync read {detailTracker.TotalRowsRead} SQL rows; expected <= 35.");
        var detailRawQueries = detailTracker.Executed.Where(e => e.Sql.Contains("RawResponseJson", StringComparison.Ordinal)).ToList();
        Assert.Single(detailRawQueries);
        Assert.Equal(2, detailRawQueries[0].RowsRead);
    }

    private static async Task SeedOverviewParityAsync(PostgresTestDatabase pg)
    {
        await using var db = pg.NewContext();
        await SeedOverviewParityAsync(db);
    }

    private static async Task SeedOverviewParityAsync(MusicHoarderDbContext db)
    {
        var s1 = NewSong(Owner.Id, 1, "/music/rock/a.mp3", EnrichmentStatus.Matched);
        var s2 = NewSong(Owner.Id, 2, "/music/rock/b.mp3", EnrichmentStatus.NeedsReview);
        var s3 = NewSong(Owner.Id, 3, "/music/jazz/c.mp3", EnrichmentStatus.Matched);
        var s4 = NewSong(Owner.Id, 4, "/music/unjudged/d.mp3", EnrichmentStatus.Matched);
        var s5 = NewSong(Owner.Id, 5, "/root_track.mp3", EnrichmentStatus.Matched);
        var sDeleted = NewSong(Owner.Id, 6, "/music/deleted/e.mp3", EnrichmentStatus.Matched);
        sDeleted.DeletedAtUtc = Now.AddDays(-1);
        var sDuplicate = NewSong(Owner.Id, 7, "/music/dup/f.mp3", EnrichmentStatus.Matched);
        sDuplicate.IsDuplicate = true;
        var sPending = NewSong(Owner.Id, 8, "/music/pending/g.mp3", EnrichmentStatus.Pending);
        var sForeign = NewSong(OtherUser.Id, 9, "/foreign/dir/h.mp3", EnrichmentStatus.Matched);

        db.Songs.AddRange(s1, s2, s3, s4, s5, sDeleted, sDuplicate, sPending, sForeign);
        await db.SaveChangesAsync();

        var tiedTime = Now.AddHours(-2);
        db.SongQualityGrades.AddRange(
            // s1: superseded older grade + newer active Wrong grade with valid issues + dismissed flag
            new SongQualityGrade
            {
                SongId = s1.Id, OwnerUserId = Owner.Id, Score = 95, Verdict = SongQualityVerdict.Excellent,
                EnrichmentStatusAtGrade = "Matched", PromptVersion = QualityGradingPrompt.Version, Model = CurrentModel,
                GradedAtUtc = Now.AddDays(-5), IssuesJson = """[{"code":"old_issue","severity":"low"}]""",
            },
            new SongQualityGrade
            {
                SongId = s1.Id, OwnerUserId = Owner.Id, Score = 15, Verdict = SongQualityVerdict.Wrong,
                EnrichmentStatusAtGrade = "MATCHED", PromptVersion = QualityGradingPrompt.Version, Model = CurrentModel,
                GradedAtUtc = Now.AddDays(-1), DismissedAtUtc = Now.AddHours(-1),
                IssuesJson = """[{"code":"artist_changed","severity":"high"},{"code":"wrong_album","severity":"medium"},{"code":"  "}]""",
            },
            // s2: NeedsReview + Questionable (Flagged + AI-flagged) + outdated prompt version + malformed JSON
            new SongQualityGrade
            {
                SongId = s2.Id, OwnerUserId = Owner.Id, Score = 45, Verdict = SongQualityVerdict.Questionable,
                EnrichmentStatusAtGrade = "needsreview", PromptVersion = QualityGradingPrompt.Version - 1, Model = CurrentModel,
                GradedAtUtc = Now.AddDays(-2), IssuesJson = "not-json",
            },
            // s3: tied GradedAtUtc (both rows survive LatestPerSong) + outdated null Model + valid issues
            new SongQualityGrade
            {
                SongId = s3.Id, OwnerUserId = Owner.Id, Score = 90, Verdict = SongQualityVerdict.Excellent,
                EnrichmentStatusAtGrade = "Matched", PromptVersion = QualityGradingPrompt.Version, Model = null,
                GradedAtUtc = tiedTime, IssuesJson = """[{"code":"artist_changed","severity":"low"}]""",
            },
            new SongQualityGrade
            {
                SongId = s3.Id, OwnerUserId = Owner.Id, Score = 85, Verdict = SongQualityVerdict.Good,
                EnrichmentStatusAtGrade = "Matched", PromptVersion = QualityGradingPrompt.Version, Model = "older/model",
                GradedAtUtc = tiedTime, IssuesJson = "{}",
            },
            // s4: Ungradeable only (score 0 excluded from avg) + empty array JSON
            new SongQualityGrade
            {
                SongId = s4.Id, OwnerUserId = Owner.Id, Score = 0, Verdict = SongQualityVerdict.Ungradeable,
                EnrichmentStatusAtGrade = "Matched", PromptVersion = QualityGradingPrompt.Version, Model = CurrentModel,
                GradedAtUtc = Now.AddDays(-3), IssuesJson = "[]",
            },
            // s5: root path + null/whitespace/non-object array JSON
            new SongQualityGrade
            {
                SongId = s5.Id, OwnerUserId = Owner.Id, Score = 98, Verdict = SongQualityVerdict.Excellent,
                EnrichmentStatusAtGrade = "Matched", PromptVersion = QualityGradingPrompt.Version, Model = CurrentModel,
                GradedAtUtc = Now.AddDays(-4), IssuesJson = "[123]",
            },
            // sDeleted: graded deleted song (must be excluded)
            new SongQualityGrade
            {
                SongId = sDeleted.Id, OwnerUserId = Owner.Id, Score = 10, Verdict = SongQualityVerdict.Wrong,
                EnrichmentStatusAtGrade = "Matched", PromptVersion = QualityGradingPrompt.Version, Model = CurrentModel,
                GradedAtUtc = Now.AddDays(-1), IssuesJson = """[{"code":"deleted_issue","severity":"high"}]""",
            },
            // sForeign: OtherUser's song
            new SongQualityGrade
            {
                SongId = sForeign.Id, OwnerUserId = OtherUser.Id, Score = 77, Verdict = SongQualityVerdict.Good,
                EnrichmentStatusAtGrade = "Matched", PromptVersion = QualityGradingPrompt.Version, Model = CurrentModel,
                GradedAtUtc = Now.AddDays(-1), IssuesJson = """[{"code":"foreign_issue","severity":"low"}]""",
            });
        await db.SaveChangesAsync();
    }

    private static async Task SeedInsightParityAsync(PostgresTestDatabase pg)
    {
        await using var db = pg.NewContext();
        await SeedInsightParityAsync(db);
    }

    private static async Task SeedInsightParityAsync(MusicHoarderDbContext db)
    {
        var songs = new List<SongMetadata>();
        for (var i = 1; i <= 10; i++)
        {
            var s = NewSong(Owner.Id, i, $"/music/s{i}.mp3", i == 10 ? EnrichmentStatus.NeedsReview : EnrichmentStatus.Matched);
            s.EnrichedAtUtc = Now.AddDays(-10);
            songs.Add(s);
        }
        // Re-enriched after grade
        songs[3].EnrichedAtUtc = Now.AddDays(-1);
        // Non-gradeable songs that must be ignored
        var dup = NewSong(Owner.Id, 11, "/music/dup.mp3", EnrichmentStatus.Matched);
        dup.IsDuplicate = true;
        var synth = NewSong(Owner.Id, 12, "/music/synth.mp3", EnrichmentStatus.Matched);
        synth.IsSynthetic = true;
        var del = NewSong(Owner.Id, 13, "/music/del.mp3", EnrichmentStatus.Matched);
        del.DeletedAtUtc = Now.AddDays(-1);
        var pend = NewSong(Owner.Id, 14, "/music/pend.mp3", EnrichmentStatus.Pending);
        var foreign = NewSong(OtherUser.Id, 15, "/music/foreign.mp3", EnrichmentStatus.Matched);

        db.Songs.AddRange(songs);
        db.Songs.AddRange(dup, synth, del, pend, foreign);
        await db.SaveChangesAsync();

        var tiedAt = Now.AddDays(-2);
        db.SongQualityGrades.AddRange(
            // songs[0]: Excellent (95), current, outdated prompt
            new SongQualityGrade
            {
                SongId = songs[0].Id, OwnerUserId = Owner.Id, Score = 95, Verdict = SongQualityVerdict.Excellent,
                Summary = "great", PromptVersion = QualityGradingPrompt.Version - 1, Model = CurrentModel,
                GradedAtUtc = Now.AddDays(-1),
            },
            // songs[1]: Wrong (20), superseded older grade 40 days ago (sets oldest outside 30d window)
            new SongQualityGrade
            {
                SongId = songs[1].Id, OwnerUserId = Owner.Id, Score = 80, Verdict = SongQualityVerdict.Good,
                Summary = "old", PromptVersion = QualityGradingPrompt.Version, Model = CurrentModel,
                GradedAtUtc = Now.AddDays(-40),
            },
            new SongQualityGrade
            {
                SongId = songs[1].Id, OwnerUserId = Owner.Id, Score = 20, Verdict = SongQualityVerdict.Wrong,
                Summary = "wrong", PromptVersion = QualityGradingPrompt.Version, Model = null,
                GradedAtUtc = Now.AddDays(-2),
            },
            // songs[2]: never graded -> waiting
            // songs[3]: graded 3 days ago, re-enriched 1 day ago -> waiting
            new SongQualityGrade
            {
                SongId = songs[3].Id, OwnerUserId = Owner.Id, Score = 80, Verdict = SongQualityVerdict.Good,
                Summary = "ok", PromptVersion = QualityGradingPrompt.Version, Model = CurrentModel,
                GradedAtUtc = Now.AddDays(-3),
            },
            // songs[4]: blank grade (empty reply) -> waiting
            new SongQualityGrade
            {
                SongId = songs[4].Id, OwnerUserId = Owner.Id, Score = 0, Verdict = SongQualityVerdict.Ungradeable,
                Summary = null, RawResponseJson = "{}", PromptVersion = QualityGradingPrompt.Version, Model = CurrentModel,
                GradedAtUtc = Now.AddDays(-1),
            },
            // songs[5]: blank AND outdated grade -> waiting (must NOT count in outdated or ungradeable)
            new SongQualityGrade
            {
                SongId = songs[5].Id, OwnerUserId = Owner.Id, Score = 0, Verdict = SongQualityVerdict.Ungradeable,
                Summary = "", RawResponseJson = "", PromptVersion = QualityGradingPrompt.Version - 1, Model = "old/model",
                GradedAtUtc = Now.AddDays(-1),
            },
            // songs[6]: genuine summary-less Ungradeable -> NOT blank, counts as Ungradeable
            new SongQualityGrade
            {
                SongId = songs[6].Id, OwnerUserId = Owner.Id, Score = 0, Verdict = SongQualityVerdict.Ungradeable,
                Summary = null, RawResponseJson = """{"verdict":"ungradeable"}""", PromptVersion = QualityGradingPrompt.Version, Model = CurrentModel,
                GradedAtUtc = Now.AddDays(-5),
            },
            // songs[7]: Ungradeable with summary -> counts as Ungradeable
            new SongQualityGrade
            {
                SongId = songs[7].Id, OwnerUserId = Owner.Id, Score = 0, Verdict = SongQualityVerdict.Ungradeable,
                Summary = "no data", PromptVersion = QualityGradingPrompt.Version, Model = CurrentModel,
                GradedAtUtc = Now.AddDays(-12),
            },
            // songs[8]: tied GradedAtUtc -> higher Id wins (Questionable, score 55)
            new SongQualityGrade
            {
                SongId = songs[8].Id, OwnerUserId = Owner.Id, Score = 10, Verdict = SongQualityVerdict.Wrong,
                Summary = "first", PromptVersion = QualityGradingPrompt.Version, Model = CurrentModel,
                GradedAtUtc = tiedAt,
            },
            new SongQualityGrade
            {
                SongId = songs[8].Id, OwnerUserId = Owner.Id, Score = 55, Verdict = SongQualityVerdict.Questionable,
                Summary = "second", PromptVersion = QualityGradingPrompt.Version, Model = CurrentModel,
                GradedAtUtc = tiedAt,
            },
            // songs[9]: Good (100 -> bucket 9), graded 25 days ago (in 30d series, outside 14d sparkline)
            new SongQualityGrade
            {
                SongId = songs[9].Id, OwnerUserId = Owner.Id, Score = 100, Verdict = SongQualityVerdict.Good,
                Summary = "solid", PromptVersion = QualityGradingPrompt.Version, Model = CurrentModel,
                GradedAtUtc = Now.AddDays(-25),
            },
            // foreign: OtherUser's grade (must be excluded in Owner-scoped queries and isolated in OtherUser-scoped queries)
            new SongQualityGrade
            {
                SongId = foreign.Id, OwnerUserId = OtherUser.Id, Score = 77, Verdict = SongQualityVerdict.Good,
                Summary = "foreign", PromptVersion = QualityGradingPrompt.Version, Model = CurrentModel,
                GradedAtUtc = Now.AddDays(-1),
            });

        var a1 = new CanonicalAlbum { ArtistKey = "a", AlbumKey = "al1", Status = CanonicalAlbumStatus.Fetched };
        var a2 = new CanonicalAlbum { ArtistKey = "a", AlbumKey = "al2", Status = CanonicalAlbumStatus.Fetched };
        db.CanonicalAlbums.AddRange(a1, a2);
        await db.SaveChangesAsync();

        db.CanonicalAlbumQualityGrades.Add(new CanonicalAlbumQualityGrade
        {
            CanonicalAlbumId = a1.Id, OwnerUserId = Owner.Id, Score = 88, Verdict = SongQualityVerdict.Good,
            GradedAtUtc = Now.AddDays(-1),
        });
        db.GraderComparisonRuns.Add(new GraderComparisonRun
        {
            OwnerUserId = Owner.Id, SubjectKind = GraderSubjectKind.Song, SubjectId = songs[0].Id,
            Arm = GraderArm.Decision, Model = "shadow/model",
            InputFingerprint = "fp", CreatedAtUtc = Now.AddDays(-2),
        });
        await db.SaveChangesAsync();
    }

    private static SongMetadata NewSong(Guid ownerId, int n, string sourcePath, EnrichmentStatus status) => new()
    {
        OwnerUserId = ownerId,
        SourcePath = sourcePath,
        FileName = Path.GetFileName(sourcePath),
        Extension = ".mp3",
        FileSizeBytes = 1_000_000,
        LastModifiedUtc = Now.AddDays(-20),
        IndexedAtUtc = Now.AddDays(-20),
        Title = $"Song {n}",
        Artist = "Artist",
        Album = "Album",
        EnrichmentStatus = status,
    };

    private static IOptionsMonitor<QualityGradingOptions> Opts(string model = CurrentModel, string apiKey = "") =>
        new TestOptionsMonitor(new QualityGradingOptions
        {
            Model = model,
            ApiKey = apiKey,
            AutoGradeAfterEnrichment = true,
        });

    private static JsonObject ToJsonObject(IResult result)
    {
        var value = ((IValueHttpResult)result).Value!;
        return JsonSerializer.SerializeToNode(value, value.GetType(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
    }

    private sealed class TestOptionsMonitor(QualityGradingOptions value) : IOptionsMonitor<QualityGradingOptions>
    {
        public QualityGradingOptions CurrentValue { get; } = value;
        public QualityGradingOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<QualityGradingOptions, string?> listener) => null;
    }

    private sealed class FixedTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class FakeRuntimeSettings(bool enabled) : IRuntimeSettingsService
    {
        public Task<EffectiveSettings> GetAsync(CancellationToken ct = default) =>
            Task.FromResult(new EffectiveSettings(
                true, true, true, true, true, true, enabled, true, false, false, null,
                LyricsAutoSyncEnabled: false, LyricsAutoSyncChosen: true, AutoDownloadMusicVideos: false));

        public Task<EffectiveSettings> UpdateAsync(RuntimeSettingsUpdate update, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class RowCountingCommandInterceptor : DbCommandInterceptor
    {
        public List<ExecutedQuery> Executed { get; } = [];
        public int TotalRowsRead => Executed.Sum(e => e.RowsRead);

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            var entry = new ExecutedQuery(command.CommandText);
            Executed.Add(entry);
            return ValueTask.FromResult<DbDataReader>(new CountingDataReader(result, entry));
        }

        public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
        {
            var entry = new ExecutedQuery(command.CommandText);
            Executed.Add(entry);
            return new CountingDataReader(result, entry);
        }

        public sealed class ExecutedQuery(string sql)
        {
            public string Sql { get; } = sql;
            public int RowsRead { get; set; }
        }

        private sealed class CountingDataReader(DbDataReader inner, ExecutedQuery entry) : DbDataReader
        {
            public override bool Read()
            {
                var ok = inner.Read();
                if (ok) entry.RowsRead++;
                return ok;
            }

            public override async Task<bool> ReadAsync(CancellationToken cancellationToken)
            {
                var ok = await inner.ReadAsync(cancellationToken);
                if (ok) entry.RowsRead++;
                return ok;
            }

            public override int FieldCount => inner.FieldCount;
            public override object this[int ordinal] => inner[ordinal];
            public override object this[string name] => inner[name];
            public override int RecordsAffected => inner.RecordsAffected;
            public override bool HasRows => inner.HasRows;
            public override bool IsClosed => inner.IsClosed;
            public override int Depth => inner.Depth;
            public override bool GetBoolean(int ordinal) => inner.GetBoolean(ordinal);
            public override byte GetByte(int ordinal) => inner.GetByte(ordinal);
            public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => inner.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);
            public override char GetChar(int ordinal) => inner.GetChar(ordinal);
            public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => inner.GetChars(ordinal, dataOffset, buffer, bufferOffset, length);
            public override string GetDataTypeName(int ordinal) => inner.GetDataTypeName(ordinal);
            public override DateTime GetDateTime(int ordinal) => inner.GetDateTime(ordinal);
            public override decimal GetDecimal(int ordinal) => inner.GetDecimal(ordinal);
            public override double GetDouble(int ordinal) => inner.GetDouble(ordinal);
            public override System.Collections.IEnumerator GetEnumerator() => inner.GetEnumerator();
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
            public override Task<bool> IsDBNullAsync(int ordinal, CancellationToken cancellationToken) => inner.IsDBNullAsync(ordinal, cancellationToken);
            public override T GetFieldValue<T>(int ordinal) => inner.GetFieldValue<T>(ordinal);
            public override Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken cancellationToken) => inner.GetFieldValueAsync<T>(ordinal, cancellationToken);
            public override bool NextResult() => inner.NextResult();
            public override Task<bool> NextResultAsync(CancellationToken cancellationToken) => inner.NextResultAsync(cancellationToken);
            public override async ValueTask DisposeAsync()
            {
                await inner.DisposeAsync();
                await base.DisposeAsync();
            }
            protected override void Dispose(bool disposing)
            {
                if (disposing) inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
