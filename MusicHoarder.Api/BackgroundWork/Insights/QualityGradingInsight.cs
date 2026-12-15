using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.BackgroundWork.Charts;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Quality;
using MusicHoarder.Api.Settings;

namespace MusicHoarder.Api.BackgroundWork.Insights;

public sealed class QualityGradingInsight(
    MusicHoarderDbContext db,
    IOptionsMonitor<QualityGradingOptions> options,
    IRuntimeSettingsService runtimeSettings,
    BackgroundWorkStatus status,
    TimeProvider time) : IBackgroundJobInsight
{
    private const int DailyBuckets = 30;
    private const int RateWindowDays = 7;

    private static readonly (SongQualityVerdict Verdict, string Label, string Tone)[] Verdicts =
    [
        (SongQualityVerdict.Excellent, "Excellent", BackgroundTone.Good),
        (SongQualityVerdict.Good, "Good", BackgroundTone.Good),
        (SongQualityVerdict.Questionable, "Questionable", BackgroundTone.Warning),
        (SongQualityVerdict.Wrong, "Wrong", BackgroundTone.Bad),
        (SongQualityVerdict.Ungradeable, "Could not be judged", BackgroundTone.Muted),
    ];

    public string Id => BackgroundJobIds.QualityGrading;

    private sealed record SummaryData(
        DateTime Now,
        int Gradeable,
        int Waiting,
        DateTime? LastWorkedAtUtc,
        IReadOnlyList<double> Trend,
        double RatePerDay,
        string? OffReason);

    private sealed record DetailData(
        SummaryData Summary,
        Dictionary<SongQualityVerdict, int> Current,
        int[] ScoreHistogram,
        int Outdated,
        IReadOnlyList<SeriesPointDto> DailyByVerdict);

    private sealed class SummaryCountsSqlRow
    {
        public int Gradeable { get; init; }
        public int SqlWaiting { get; init; }
    }

    private sealed class DetailCountsSqlRow
    {
        public int Gradeable { get; init; }
        public int SqlWaiting { get; init; }
        public int Excellent { get; init; }
        public int Good { get; init; }
        public int Questionable { get; init; }
        public int Wrong { get; init; }
        public int Ungradeable { get; init; }
        public int Outdated { get; init; }
        public int B0 { get; init; }
        public int B1 { get; init; }
        public int B2 { get; init; }
        public int B3 { get; init; }
        public int B4 { get; init; }
        public int B5 { get; init; }
        public int B6 { get; init; }
        public int B7 { get; init; }
        public int B8 { get; init; }
        public int B9 { get; init; }
    }

    private sealed class MaybeBlankGradeSqlRow
    {
        public SongQualityVerdict Verdict { get; init; }
        public string? Summary { get; init; }
        public string? RawResponseJson { get; init; }
        public int PromptVersion { get; init; }
        public string? Model { get; init; }
    }

    private sealed class ActivitySummarySqlRow
    {
        public DateTime? Oldest { get; init; }
        public DateTime? LastWorkedAtUtc { get; init; }
        public int Rate7dCount { get; init; }
    }

    private sealed class DailyTotalSqlRow
    {
        public DateTime DayUtc { get; init; }
        public int Count { get; init; }
    }

    private sealed class DailyVerdictSqlRow
    {
        public DateTime DayUtc { get; init; }
        public SongQualityVerdict Verdict { get; init; }
        public int Count { get; init; }
    }

    private async Task<string?> ResolveOffReasonAsync(QualityGradingOptions opts, CancellationToken ct)
    {
        var enabled = (await runtimeSettings.GetAsync(ct)).QualityGradingEnabled;
        return !opts.HasCredentials
            ? "Off: no grading model is configured."
            : !enabled
                ? "Off: quality grading is switched off in Settings."
                : !opts.AutoGradeAfterEnrichment
                    ? "Off: automatic grading is switched off; songs are graded by hand."
                    : null;
    }

    private async Task<SummaryData> LoadSummaryAsync(MusicHoarderDbContext context, CancellationToken ct)
    {
        if (!context.Database.IsRelational())
            return (await LoadInMemoryAsync(context, ct)).Summary;

        var now = time.GetUtcNow().UtcDateTime;
        var opts = options.CurrentValue;
        var ownerId = WellKnownUsers.OwnerId;
        var filterUserId = context.CurrentFilterUserId;

        var counts = await QuerySummaryCountsSqlAsync(context, ownerId, filterUserId, ct);
        var maybeBlankRows = await QueryCurrentMaybeBlankSqlAsync(context, ownerId, filterUserId, ct);
        var blankCount = maybeBlankRows.Count(g => BlankGrade.IsBlank(g.Verdict, g.Summary, g.RawResponseJson));
        var waiting = counts.SqlWaiting + blankCount;

        var monthAgo = now.AddDays(-DailyBuckets);
        var weekAgo = now.AddDays(-RateWindowDays);
        var activity = await QueryActivitySummarySqlAsync(context, filterUserId, monthAgo, weekAgo, ct);

        var trendStartUtc = DateTime.SpecifyKind(now.Date, DateTimeKind.Utc).AddDays(-(TimeBuckets.TrendDays - 1));
        var trendEndExclusiveUtc = DateTime.SpecifyKind(now.Date, DateTimeKind.Utc).AddDays(1);
        var dailyTotals = await QueryDailyTotalsSqlAsync(context, filterUserId, trendStartUtc, trendEndExclusiveUtc, ct);
        var trend = TimeBuckets.DailyTotals(
            now, TimeBuckets.TrendDays,
            dailyTotals.Select(r => (DateTime.SpecifyKind(r.DayUtc, DateTimeKind.Utc), (double)r.Count)));

        var rate = EtaEstimator.RatePerDay(activity.Rate7dCount, activity.Oldest, now, RateWindowDays);
        var offReason = await ResolveOffReasonAsync(opts, ct);

        return new SummaryData(now, counts.Gradeable, waiting, activity.LastWorkedAtUtc, trend, rate, offReason);
    }

    private async Task<DetailData> LoadDetailAsync(MusicHoarderDbContext context, CancellationToken ct)
    {
        if (!context.Database.IsRelational())
            return await LoadInMemoryAsync(context, ct);

        var now = time.GetUtcNow().UtcDateTime;
        var opts = options.CurrentValue;
        var ownerId = WellKnownUsers.OwnerId;
        var filterUserId = context.CurrentFilterUserId;

        var counts = await QueryDetailCountsSqlAsync(context, ownerId, filterUserId, opts.Model, ct);
        var maybeBlankRows = await QueryCurrentMaybeBlankSqlAsync(context, ownerId, filterUserId, ct);

        var blankCount = 0;
        var blankOutdatedCount = 0;
        foreach (var row in maybeBlankRows)
        {
            if (!BlankGrade.IsBlank(row.Verdict, row.Summary, row.RawResponseJson))
                continue;
            blankCount++;
            if (GradeFreshness.IsSongGradeOutdated(row.PromptVersion, row.Model, opts.Model))
                blankOutdatedCount++;
        }

        var waiting = counts.SqlWaiting + blankCount;
        var current = new Dictionary<SongQualityVerdict, int>
        {
            [SongQualityVerdict.Excellent] = counts.Excellent,
            [SongQualityVerdict.Good] = counts.Good,
            [SongQualityVerdict.Questionable] = counts.Questionable,
            [SongQualityVerdict.Wrong] = counts.Wrong,
            [SongQualityVerdict.Ungradeable] = counts.Ungradeable - blankCount,
        };
        var histogram = new[]
        {
            counts.B0, counts.B1, counts.B2, counts.B3, counts.B4,
            counts.B5, counts.B6, counts.B7, counts.B8, counts.B9,
        };
        var outdated = counts.Outdated - blankOutdatedCount;

        var monthAgo = now.AddDays(-DailyBuckets);
        var weekAgo = now.AddDays(-RateWindowDays);
        var activity = await QueryActivitySummarySqlAsync(context, filterUserId, monthAgo, weekAgo, ct);

        var seriesStartUtc = DateTime.SpecifyKind(now.Date, DateTimeKind.Utc).AddDays(-(DailyBuckets - 1));
        var seriesEndExclusiveUtc = DateTime.SpecifyKind(now.Date, DateTimeKind.Utc).AddDays(1);
        var dailyVerdicts = await QueryDailyVerdictsSqlAsync(context, filterUserId, seriesStartUtc, seriesEndExclusiveUtc, ct);

        var dailyByVerdict = TimeBuckets.Fill(
            now, hourly: false, DailyBuckets, Verdicts.Length,
            dailyVerdicts.Select(r => (
                DateTime.SpecifyKind(r.DayUtc, DateTimeKind.Utc),
                Array.FindIndex(Verdicts, v => v.Verdict == r.Verdict),
                (double)r.Count)));

        var trend = TimeBuckets.DailyTotals(
            now, TimeBuckets.TrendDays,
            dailyVerdicts.Select(r => (DateTime.SpecifyKind(r.DayUtc, DateTimeKind.Utc), (double)r.Count)));

        var rate = EtaEstimator.RatePerDay(activity.Rate7dCount, activity.Oldest, now, RateWindowDays);
        var offReason = await ResolveOffReasonAsync(opts, ct);

        var summary = new SummaryData(now, counts.Gradeable, waiting, activity.LastWorkedAtUtc, trend, rate, offReason);
        return new DetailData(summary, current, histogram, outdated, dailyByVerdict);
    }

    private static async Task<SummaryCountsSqlRow> QuerySummaryCountsSqlAsync(
        MusicHoarderDbContext context, Guid libraryOwnerId, Guid? filterUserId, CancellationToken ct)
    {
        if (filterUserId is { } filterOwnerId && filterOwnerId != libraryOwnerId)
            return new SummaryCountsSqlRow();

        const int matched = (int)EnrichmentStatus.Matched;
        const int needsReview = (int)EnrichmentStatus.NeedsReview;

        SummaryCountsSqlRow? row;
        if (filterUserId is { } scopedOwnerId)
        {
            row = await context.Database
                .SqlQuery<SummaryCountsSqlRow>($"""
                    WITH gradeable_songs AS (
                        SELECT s."Id", s."EnrichedAtUtc"
                        FROM "Songs" s
                        WHERE s."OwnerUserId" = {scopedOwnerId}
                          AND s."DeletedAtUtc" IS NULL
                          AND NOT s."IsSynthetic"
                          AND NOT s."IsDuplicate"
                          AND s."EnrichmentStatus" IN ({matched}, {needsReview})
                    ),
                    latest_grade AS (
                        SELECT DISTINCT ON (g."SongId")
                            g."SongId",
                            g."Id",
                            g."GradedAtUtc"
                        FROM "SongQualityGrades" g
                        INNER JOIN gradeable_songs gs ON gs."Id" = g."SongId"
                        WHERE g."OwnerUserId" = {scopedOwnerId}
                        ORDER BY g."SongId", g."GradedAtUtc" DESC, g."Id" DESC
                    )
                    SELECT
                        COUNT(*)::int AS "Gradeable",
                        COUNT(*) FILTER (
                            WHERE lg."Id" IS NULL
                               OR (gs."EnrichedAtUtc" IS NOT NULL AND lg."GradedAtUtc" < gs."EnrichedAtUtc")
                        )::int AS "SqlWaiting"
                    FROM gradeable_songs gs
                    LEFT JOIN latest_grade lg ON lg."SongId" = gs."Id"
                    """)
                .SingleOrDefaultAsync(ct);
        }
        else
        {
            row = await context.Database
                .SqlQuery<SummaryCountsSqlRow>($"""
                    WITH gradeable_songs AS (
                        SELECT s."Id", s."EnrichedAtUtc"
                        FROM "Songs" s
                        WHERE s."OwnerUserId" = {libraryOwnerId}
                          AND s."DeletedAtUtc" IS NULL
                          AND NOT s."IsSynthetic"
                          AND NOT s."IsDuplicate"
                          AND s."EnrichmentStatus" IN ({matched}, {needsReview})
                    ),
                    latest_grade AS (
                        SELECT DISTINCT ON (g."SongId")
                            g."SongId",
                            g."Id",
                            g."GradedAtUtc"
                        FROM "SongQualityGrades" g
                        INNER JOIN gradeable_songs gs ON gs."Id" = g."SongId"
                        ORDER BY g."SongId", g."GradedAtUtc" DESC, g."Id" DESC
                    )
                    SELECT
                        COUNT(*)::int AS "Gradeable",
                        COUNT(*) FILTER (
                            WHERE lg."Id" IS NULL
                               OR (gs."EnrichedAtUtc" IS NOT NULL AND lg."GradedAtUtc" < gs."EnrichedAtUtc")
                        )::int AS "SqlWaiting"
                    FROM gradeable_songs gs
                    LEFT JOIN latest_grade lg ON lg."SongId" = gs."Id"
                    """)
                .SingleOrDefaultAsync(ct);
        }

        return row ?? new SummaryCountsSqlRow();
    }

    private static async Task<DetailCountsSqlRow> QueryDetailCountsSqlAsync(
        MusicHoarderDbContext context, Guid libraryOwnerId, Guid? filterUserId, string currentModel, CancellationToken ct)
    {
        if (filterUserId is { } filterOwnerId && filterOwnerId != libraryOwnerId)
            return new DetailCountsSqlRow();

        const int matched = (int)EnrichmentStatus.Matched;
        const int needsReview = (int)EnrichmentStatus.NeedsReview;
        const int promptVersion = QualityGradingPrompt.Version;
        const int ungradeable = (int)SongQualityVerdict.Ungradeable;
        const int wrong = (int)SongQualityVerdict.Wrong;
        const int questionable = (int)SongQualityVerdict.Questionable;
        const int good = (int)SongQualityVerdict.Good;
        const int excellent = (int)SongQualityVerdict.Excellent;

        DetailCountsSqlRow? row;
        if (filterUserId is { } scopedOwnerId)
        {
            row = await context.Database
                .SqlQuery<DetailCountsSqlRow>($"""
                    WITH gradeable_songs AS (
                        SELECT s."Id", s."EnrichedAtUtc"
                        FROM "Songs" s
                        WHERE s."OwnerUserId" = {scopedOwnerId}
                          AND s."DeletedAtUtc" IS NULL
                          AND NOT s."IsSynthetic"
                          AND NOT s."IsDuplicate"
                          AND s."EnrichmentStatus" IN ({matched}, {needsReview})
                    ),
                    latest_grade AS (
                        SELECT DISTINCT ON (g."SongId")
                            g."SongId",
                            g."Id",
                            g."GradedAtUtc",
                            g."Score",
                            g."Verdict",
                            g."PromptVersion",
                            g."Model"
                        FROM "SongQualityGrades" g
                        INNER JOIN gradeable_songs gs ON gs."Id" = g."SongId"
                        WHERE g."OwnerUserId" = {scopedOwnerId}
                        ORDER BY g."SongId", g."GradedAtUtc" DESC, g."Id" DESC
                    ),
                    classified AS (
                        SELECT
                            (lg."Id" IS NOT NULL AND (gs."EnrichedAtUtc" IS NULL OR lg."GradedAtUtc" >= gs."EnrichedAtUtc")) AS is_current,
                            lg."Verdict",
                            lg."Score",
                            lg."PromptVersion",
                            lg."Model",
                            LEAST(9, GREATEST(0, COALESCE(lg."Score", 0)) / 10) AS bucket
                        FROM gradeable_songs gs
                        LEFT JOIN latest_grade lg ON lg."SongId" = gs."Id"
                    )
                    SELECT
                        COUNT(*)::int AS "Gradeable",
                        COUNT(*) FILTER (WHERE NOT is_current)::int AS "SqlWaiting",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" = {excellent})::int AS "Excellent",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" = {good})::int AS "Good",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" = {questionable})::int AS "Questionable",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" = {wrong})::int AS "Wrong",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" = {ungradeable})::int AS "Ungradeable",
                        COUNT(*) FILTER (WHERE is_current AND ("PromptVersion" <> {promptVersion} OR "Model" IS DISTINCT FROM {currentModel}))::int AS "Outdated",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 0)::int AS "B0",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 1)::int AS "B1",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 2)::int AS "B2",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 3)::int AS "B3",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 4)::int AS "B4",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 5)::int AS "B5",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 6)::int AS "B6",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 7)::int AS "B7",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 8)::int AS "B8",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 9)::int AS "B9"
                    FROM classified
                    """)
                .SingleOrDefaultAsync(ct);
        }
        else
        {
            row = await context.Database
                .SqlQuery<DetailCountsSqlRow>($"""
                    WITH gradeable_songs AS (
                        SELECT s."Id", s."EnrichedAtUtc"
                        FROM "Songs" s
                        WHERE s."OwnerUserId" = {libraryOwnerId}
                          AND s."DeletedAtUtc" IS NULL
                          AND NOT s."IsSynthetic"
                          AND NOT s."IsDuplicate"
                          AND s."EnrichmentStatus" IN ({matched}, {needsReview})
                    ),
                    latest_grade AS (
                        SELECT DISTINCT ON (g."SongId")
                            g."SongId",
                            g."Id",
                            g."GradedAtUtc",
                            g."Score",
                            g."Verdict",
                            g."PromptVersion",
                            g."Model"
                        FROM "SongQualityGrades" g
                        INNER JOIN gradeable_songs gs ON gs."Id" = g."SongId"
                        ORDER BY g."SongId", g."GradedAtUtc" DESC, g."Id" DESC
                    ),
                    classified AS (
                        SELECT
                            (lg."Id" IS NOT NULL AND (gs."EnrichedAtUtc" IS NULL OR lg."GradedAtUtc" >= gs."EnrichedAtUtc")) AS is_current,
                            lg."Verdict",
                            lg."Score",
                            lg."PromptVersion",
                            lg."Model",
                            LEAST(9, GREATEST(0, COALESCE(lg."Score", 0)) / 10) AS bucket
                        FROM gradeable_songs gs
                        LEFT JOIN latest_grade lg ON lg."SongId" = gs."Id"
                    )
                    SELECT
                        COUNT(*)::int AS "Gradeable",
                        COUNT(*) FILTER (WHERE NOT is_current)::int AS "SqlWaiting",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" = {excellent})::int AS "Excellent",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" = {good})::int AS "Good",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" = {questionable})::int AS "Questionable",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" = {wrong})::int AS "Wrong",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" = {ungradeable})::int AS "Ungradeable",
                        COUNT(*) FILTER (WHERE is_current AND ("PromptVersion" <> {promptVersion} OR "Model" IS DISTINCT FROM {currentModel}))::int AS "Outdated",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 0)::int AS "B0",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 1)::int AS "B1",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 2)::int AS "B2",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 3)::int AS "B3",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 4)::int AS "B4",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 5)::int AS "B5",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 6)::int AS "B6",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 7)::int AS "B7",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 8)::int AS "B8",
                        COUNT(*) FILTER (WHERE is_current AND "Verdict" <> {ungradeable} AND bucket = 9)::int AS "B9"
                    FROM classified
                    """)
                .SingleOrDefaultAsync(ct);
        }

        return row ?? new DetailCountsSqlRow();
    }

    private static async Task<List<MaybeBlankGradeSqlRow>> QueryCurrentMaybeBlankSqlAsync(
        MusicHoarderDbContext context, Guid libraryOwnerId, Guid? filterUserId, CancellationToken ct)
    {
        if (filterUserId is { } filterOwnerId && filterOwnerId != libraryOwnerId)
            return [];

        const int matched = (int)EnrichmentStatus.Matched;
        const int needsReview = (int)EnrichmentStatus.NeedsReview;
        const int ungradeable = (int)SongQualityVerdict.Ungradeable;

        if (filterUserId is { } scopedOwnerId)
        {
            return await context.Database
                .SqlQuery<MaybeBlankGradeSqlRow>($"""
                    SELECT
                        g."Verdict" AS "Verdict",
                        g."Summary" AS "Summary",
                        g."RawResponseJson" AS "RawResponseJson",
                        g."PromptVersion" AS "PromptVersion",
                        g."Model" AS "Model"
                    FROM "SongQualityGrades" g
                    INNER JOIN "Songs" s ON s."Id" = g."SongId"
                    WHERE g."OwnerUserId" = {scopedOwnerId}
                      AND g."Verdict" = {ungradeable}
                      AND (g."Summary" IS NULL OR g."Summary" = '')
                      AND s."OwnerUserId" = {scopedOwnerId}
                      AND s."DeletedAtUtc" IS NULL
                      AND NOT s."IsSynthetic"
                      AND NOT s."IsDuplicate"
                      AND s."EnrichmentStatus" IN ({matched}, {needsReview})
                      AND (s."EnrichedAtUtc" IS NULL OR g."GradedAtUtc" >= s."EnrichedAtUtc")
                      AND NOT EXISTS (
                          SELECT 1
                          FROM "SongQualityGrades" g2
                          WHERE g2."SongId" = g."SongId"
                            AND g2."OwnerUserId" = {scopedOwnerId}
                            AND (
                                g2."GradedAtUtc" > g."GradedAtUtc"
                                OR (g2."GradedAtUtc" = g."GradedAtUtc" AND g2."Id" > g."Id")
                            )
                      )
                    """)
                .ToListAsync(ct);
        }

        return await context.Database
            .SqlQuery<MaybeBlankGradeSqlRow>($"""
                SELECT
                    g."Verdict" AS "Verdict",
                    g."Summary" AS "Summary",
                    g."RawResponseJson" AS "RawResponseJson",
                    g."PromptVersion" AS "PromptVersion",
                    g."Model" AS "Model"
                FROM "SongQualityGrades" g
                INNER JOIN "Songs" s ON s."Id" = g."SongId"
                WHERE g."Verdict" = {ungradeable}
                  AND (g."Summary" IS NULL OR g."Summary" = '')
                  AND s."OwnerUserId" = {libraryOwnerId}
                  AND s."DeletedAtUtc" IS NULL
                  AND NOT s."IsSynthetic"
                  AND NOT s."IsDuplicate"
                  AND s."EnrichmentStatus" IN ({matched}, {needsReview})
                  AND (s."EnrichedAtUtc" IS NULL OR g."GradedAtUtc" >= s."EnrichedAtUtc")
                  AND NOT EXISTS (
                      SELECT 1
                      FROM "SongQualityGrades" g2
                      WHERE g2."SongId" = g."SongId"
                        AND (
                            g2."GradedAtUtc" > g."GradedAtUtc"
                            OR (g2."GradedAtUtc" = g."GradedAtUtc" AND g2."Id" > g."Id")
                        )
                  )
                """)
            .ToListAsync(ct);
    }

    private static async Task<ActivitySummarySqlRow> QueryActivitySummarySqlAsync(
        MusicHoarderDbContext context, Guid? filterUserId, DateTime monthAgo, DateTime weekAgo, CancellationToken ct)
    {
        ActivitySummarySqlRow? row;
        if (filterUserId is { } scopedOwnerId)
        {
            row = await context.Database
                .SqlQuery<ActivitySummarySqlRow>($"""
                    SELECT
                        MIN(g."GradedAtUtc") AS "Oldest",
                        MAX(g."GradedAtUtc") FILTER (WHERE g."GradedAtUtc" > {monthAgo}) AS "LastWorkedAtUtc",
                        COUNT(*) FILTER (WHERE g."GradedAtUtc" > {weekAgo})::int AS "Rate7dCount"
                    FROM "SongQualityGrades" g
                    WHERE g."OwnerUserId" = {scopedOwnerId}
                    """)
                .SingleOrDefaultAsync(ct);
        }
        else
        {
            row = await context.Database
                .SqlQuery<ActivitySummarySqlRow>($"""
                    SELECT
                        MIN(g."GradedAtUtc") AS "Oldest",
                        MAX(g."GradedAtUtc") FILTER (WHERE g."GradedAtUtc" > {monthAgo}) AS "LastWorkedAtUtc",
                        COUNT(*) FILTER (WHERE g."GradedAtUtc" > {weekAgo})::int AS "Rate7dCount"
                    FROM "SongQualityGrades" g
                    """)
                .SingleOrDefaultAsync(ct);
        }

        return row ?? new ActivitySummarySqlRow();
    }

    private static async Task<List<DailyTotalSqlRow>> QueryDailyTotalsSqlAsync(
        MusicHoarderDbContext context, Guid? filterUserId, DateTime startUtc, DateTime endExclusiveUtc, CancellationToken ct)
    {
        if (filterUserId is { } scopedOwnerId)
        {
            return await context.Database
                .SqlQuery<DailyTotalSqlRow>($"""
                    SELECT
                        DATE_TRUNC('day', g."GradedAtUtc", 'UTC') AS "DayUtc",
                        COUNT(*)::int AS "Count"
                    FROM "SongQualityGrades" g
                    WHERE g."OwnerUserId" = {scopedOwnerId}
                      AND g."GradedAtUtc" >= {startUtc}
                      AND g."GradedAtUtc" < {endExclusiveUtc}
                    GROUP BY 1
                    ORDER BY 1
                    """)
                .ToListAsync(ct);
        }

        return await context.Database
            .SqlQuery<DailyTotalSqlRow>($"""
                SELECT
                    DATE_TRUNC('day', g."GradedAtUtc", 'UTC') AS "DayUtc",
                    COUNT(*)::int AS "Count"
                FROM "SongQualityGrades" g
                WHERE g."GradedAtUtc" >= {startUtc}
                  AND g."GradedAtUtc" < {endExclusiveUtc}
                GROUP BY 1
                ORDER BY 1
                """)
            .ToListAsync(ct);
    }

    private static async Task<List<DailyVerdictSqlRow>> QueryDailyVerdictsSqlAsync(
        MusicHoarderDbContext context, Guid? filterUserId, DateTime startUtc, DateTime endExclusiveUtc, CancellationToken ct)
    {
        if (filterUserId is { } scopedOwnerId)
        {
            return await context.Database
                .SqlQuery<DailyVerdictSqlRow>($"""
                    SELECT
                        DATE_TRUNC('day', g."GradedAtUtc", 'UTC') AS "DayUtc",
                        g."Verdict" AS "Verdict",
                        COUNT(*)::int AS "Count"
                    FROM "SongQualityGrades" g
                    WHERE g."OwnerUserId" = {scopedOwnerId}
                      AND g."GradedAtUtc" >= {startUtc}
                      AND g."GradedAtUtc" < {endExclusiveUtc}
                    GROUP BY 1, g."Verdict"
                    ORDER BY 1, g."Verdict"
                    """)
                .ToListAsync(ct);
        }

        return await context.Database
            .SqlQuery<DailyVerdictSqlRow>($"""
                SELECT
                    DATE_TRUNC('day', g."GradedAtUtc", 'UTC') AS "DayUtc",
                    g."Verdict" AS "Verdict",
                    COUNT(*)::int AS "Count"
                FROM "SongQualityGrades" g
                WHERE g."GradedAtUtc" >= {startUtc}
                  AND g."GradedAtUtc" < {endExclusiveUtc}
                GROUP BY 1, g."Verdict"
                ORDER BY 1, g."Verdict"
                """)
            .ToListAsync(ct);
    }

    private async Task<DetailData> LoadInMemoryAsync(MusicHoarderDbContext context, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var opts = options.CurrentValue;

        var songs = await context.Songs.AsNoTracking().WhereGradeable()
            .Select(s => new { s.Id, s.EnrichedAtUtc })
            .ToListAsync(ct);
        var gradeable = songs.Select(s => s.Id).ToHashSet();

        var latest = (await context.SongQualityGrades.AsNoTracking().LatestPerSong()
                .Select(g => new
                {
                    g.Id, g.SongId, g.GradedAtUtc, g.Score, g.Verdict, g.PromptVersion, g.Model,
                    MaybeBlank = g.Verdict == SongQualityVerdict.Ungradeable && (g.Summary == null || g.Summary == ""),
                })
                .ToListAsync(ct))
            .Where(g => gradeable.Contains(g.SongId))
            .GroupBy(g => g.SongId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.GradedAtUtc).ThenByDescending(x => x.Id).First());

        var maybeBlankIds = latest.Values.Where(g => g.MaybeBlank).Select(g => g.Id).ToList();
        var blank = maybeBlankIds.Count == 0
            ? []
            : (await context.SongQualityGrades.AsNoTracking()
                    .Where(g => maybeBlankIds.Contains(g.Id))
                    .Select(g => new { g.Id, g.Verdict, g.Summary, g.RawResponseJson })
                    .ToListAsync(ct))
                .Where(g => BlankGrade.IsBlank(g.Verdict, g.Summary, g.RawResponseJson))
                .Select(g => g.Id)
                .ToHashSet();

        var current = Verdicts.ToDictionary(v => v.Verdict, _ => 0);
        var histogram = new int[10];
        var waiting = 0;
        var outdated = 0;
        foreach (var song in songs)
        {
            latest.TryGetValue(song.Id, out var grade);
            if (GradeFreshness.NeedsGrading(grade?.GradedAtUtc, song.EnrichedAtUtc, grade is not null && blank.Contains(grade.Id)))
            {
                waiting++;
                continue;
            }

            current[grade!.Verdict]++;
            if (grade.Verdict != SongQualityVerdict.Ungradeable)
                histogram[Math.Min(9, Math.Max(0, grade.Score) / 10)]++;
            if (GradeFreshness.IsSongGradeOutdated(grade.PromptVersion, grade.Model, opts.Model))
                outdated++;
        }

        var monthAgo = now.AddDays(-DailyBuckets);
        var recent = (await context.SongQualityGrades.AsNoTracking()
                .Where(g => g.GradedAtUtc > monthAgo)
                .Select(g => new { g.GradedAtUtc, g.Verdict })
                .ToListAsync(ct))
            .Select(g => (g.GradedAtUtc, g.Verdict))
            .ToList();
        var oldest = await context.SongQualityGrades.AsNoTracking().MinAsync(g => (DateTime?)g.GradedAtUtc, ct);
        var rate = EtaEstimator.RatePerDay(
            recent.Count(g => g.GradedAtUtc > now.AddDays(-RateWindowDays)), oldest, now, RateWindowDays);

        var offReason = await ResolveOffReasonAsync(opts, ct);
        var lastWorkedAtUtc = recent.Count == 0 ? (DateTime?)null : recent.Max(g => g.GradedAtUtc);
        var trend = TimeBuckets.DailyCounts(now, TimeBuckets.TrendDays, recent.Select(g => g.GradedAtUtc));
        var dailyByVerdict = TimeBuckets.Fill(
            now, hourly: false, DailyBuckets, Verdicts.Length,
            recent.Select(g => (g.GradedAtUtc, Array.FindIndex(Verdicts, v => v.Verdict == g.Verdict), 1.0)));

        var summary = new SummaryData(now, songs.Count, waiting, lastWorkedAtUtc, trend, rate, offReason);
        return new DetailData(summary, current, histogram, outdated, dailyByVerdict);
    }

    public Task<BackgroundJobSummaryDto> SummarizeAsync(CancellationToken ct)
        => SummarizeAsync(db, ct);

    public async Task<BackgroundJobSummaryDto> SummarizeAsync(MusicHoarderDbContext context, CancellationToken ct)
        => Summarize(await LoadSummaryAsync(context, ct));

    private BackgroundJobSummaryDto Summarize(SummaryData d)
    {
        var graded = d.Gradeable - d.Waiting;
        return BackgroundJobSummaries.Build(
            BackgroundJobDefinitions.QualityGrading,
            d.OffReason,
            status.Get(Id),
            d.LastWorkedAtUtc,
            new BackgroundHeadlineDto(
                graded, d.Gradeable, BackgroundFormat.Count,
                $"of {BackgroundText.Count(d.Gradeable)} enriched songs have a current grade",
                EtaEstimator.Eta(d.Waiting, d.RatePerDay, d.Now),
                d.RatePerDay > 0
                    ? $"at the last {RateWindowDays} days' rate of {BackgroundText.Count(d.RatePerDay)} grades a day"
                    : null),
            d.Trend,
            "songs graded per day");
    }

    public async Task<BackgroundJobDetailDto> DescribeAsync(CancellationToken ct)
    {
        var d = await LoadDetailAsync(db, ct);

        var segments = new List<BackgroundPanels.Segment>(
            Verdicts.Select(v => new BackgroundPanels.Segment(v.Verdict.ToString().ToLowerInvariant(), v.Label, d.Current[v.Verdict], v.Tone)))
        {
            new("waiting", "Waiting to be graded", d.Summary.Waiting, BackgroundTone.Pending,
                "Never graded, enriched again since its grade, or its grade was an empty reply."),
        };

        var histogram = d.ScoreHistogram.Select((n, i) => new BarDto(
            i == 9 ? "90 to 100" : $"{i * 10} to {i * 10 + 9}", n,
            i < 4 ? BackgroundTone.Bad : i < 7 ? BackgroundTone.Warning : BackgroundTone.Good)).ToList();

        var gradeableAlbums = db.CanonicalAlbums.AsNoTracking().WhereGradeable();
        var albumsGraded = await gradeableAlbums
            .CountAsync(a => db.CanonicalAlbumQualityGrades.Any(g => g.CanonicalAlbumId == a.Id), ct);
        var albums = await gradeableAlbums.CountAsync(ct);
        var weekAgo = d.Summary.Now.AddDays(-RateWindowDays);
        var shadowRuns = await db.GraderComparisonRuns.AsNoTracking()
            .CountAsync(r => r.Arm == GraderArm.Decision && r.CreatedAtUtc > weekAgo, ct);

        var panels = new List<BackgroundPanelDto>
        {
            BackgroundPanels.Breakdown(
                "Latest verdict of every enriched song", null, "songs", segments),
            new BarsPanelDto(
                "Scores of the current grades", "Songs the grader could not judge are not scored and are left out.",
                BackgroundFormat.Count, histogram),
            new SeriesPanelDto(
                "Grades per day by verdict, last 30 days",
                "Every grade written, including re-grades of a song.",
                "day", BackgroundFormat.Count, true,
                [.. Verdicts.Select(v => new SeriesDefinitionDto(v.Verdict.ToString().ToLowerInvariant(), v.Label, v.Tone))],
                d.DailyByVerdict,
                []),
            new FiguresPanelDto("Around the grader", null,
            [
                BackgroundPanels.Count("Albums graded", albumsGraded, $"of {BackgroundText.Count(albums)} albums matched to a catalog"),
                BackgroundPanels.Count(
                    "Grades from an older prompt or model", d.Outdated,
                    "kept as they are; regraded only when you ask", d.Outdated > 0 ? BackgroundTone.Warning : BackgroundTone.Neutral),
                BackgroundPanels.Count("Decision-model shadow grades, last 7 days", shadowRuns, "the grader trial, which never changes a grade"),
            ]),
        };

        return new BackgroundJobDetailDto(Summarize(d.Summary), panels);
    }
}
