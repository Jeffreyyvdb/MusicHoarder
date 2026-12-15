using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Quality;
using MusicHoarder.Api.Settings;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// AI library-quality grading + the raw data export used to debug bad algorithm decisions.
/// All reads go through the request-scoped (owner-filtered) DbContext, so a user only ever sees
/// their own songs and grades.
/// </summary>
public static class QualityEndpoints
{
    private static readonly EnrichmentStatus[] GradeableStatuses =
        [EnrichmentStatus.Matched, EnrichmentStatus.NeedsReview];

    public static IEndpointRouteBuilder MapQualityEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/quality/overview", GetOverview)
            .WithName("GetQualityOverview")
            .WithSummary("Library-wide AI quality rollup: verdict counts, average score, top issues, AI-flagged count, worst offenders, per-directory breakdown.")
            .WithTags("Quality")
            .RequireAdmin()
            .AllowDemoRead();

        app.MapGet("/api/quality/directories", GetDirectories)
            .WithName("GetQualityDirectories")
            .WithSummary("Per-directory AI quality rollups.")
            .WithTags("Quality")
            .RequireAdmin()
            .AllowDemoRead();

        app.MapGet("/api/quality/songs", GetSongs)
            .WithName("ListQualitySongs")
            .WithSummary("Graded songs classified into flagged / silent-failure / verified-clean, by verdict, or wrong-or-questionable (the Inbox's AI-flagged queue), worst first, paged.")
            .WithTags("Quality")
            .RequireAdmin()
            .AllowDemoRead();

        app.MapGet("/api/quality/songs/{id:int}", GetSongGrade)
            .WithName("GetSongQualityGrade")
            .WithSummary("Latest AI quality grade for one song, plus its grade history count.")
            .WithTags("Quality")
            .RequireAdmin()
            .AllowDemoRead();

        app.MapPost("/api/quality/songs/{id:int}/grade", GradeSong)
            .WithName("GradeSongQuality")
            .WithSummary("Grade one song now (forces a fresh LLM call even if unchanged).")
            .WithTags("Quality")
            .RequireAdmin();

        app.MapPost("/api/quality/songs/{id:int}/dismiss", DismissSongGrade)
            .WithName("DismissSongQualityGrade")
            .WithSummary("Dismiss the song's latest AI quality flag as a false positive so it drops from the AI flagged queue.")
            .WithTags("Quality")
            .RequireAdmin();

        app.MapPost("/api/quality/songs/{id:int}/undismiss", UndismissSongGrade)
            .WithName("UndismissSongQualityGrade")
            .WithSummary("Undo dismissal of the song's latest AI quality flag so it returns to the AI flagged queue.")
            .WithTags("Quality")
            .RequireAdmin();

        app.MapPost("/api/quality/grade-all", GradeAll)
            .WithName("GradeAllQuality")
            .WithSummary("Enqueue every gradeable song for AI grading (skips unchanged).")
            .WithTags("Quality")
            .RequireAdmin();

        app.MapPost("/api/quality/grade-outdated", GradeOutdated)
            .WithName("GradeOutdatedQuality")
            .WithSummary("Enqueue only songs whose latest grade is outdated (prompt version or model changed since it was graded).")
            .WithTags("Quality")
            .RequireAdmin();

        app.MapPost("/api/quality/grade-directory", GradeDirectory)
            .WithName("GradeDirectoryQuality")
            .WithSummary("Enqueue every gradeable song under a source directory for AI grading.")
            .WithTags("Quality")
            .RequireAdmin();

        app.MapGet("/api/quality/progress", GetProgress)
            .WithName("GetQualityProgress")
            .WithSummary("Current AI grading run progress.")
            .WithTags("Quality")
            .RequireAdmin();

        app.MapGet("/api/quality/export/songs/{id:int}", ExportSong)
            .WithName("ExportSongQuality")
            .WithSummary("Download the full dossier + grade for one song (for feeding to an agent).")
            .WithTags("Quality")
            .RequireAdmin()
            .AllowDemoRead();

        app.MapGet("/api/quality/export/directory", ExportDirectory)
            .WithName("ExportDirectoryQuality")
            .WithSummary("Download dossiers + grades for every song under a source directory.")
            .WithTags("Quality")
            .RequireAdmin()
            .AllowDemoRead();

        app.MapGet("/api/quality/export/library", ExportLibrary)
            .WithName("ExportLibraryQuality")
            .WithSummary("Download dossiers + grades for the whole library.")
            .WithTags("Quality")
            .RequireAdmin()
            .AllowDemoRead();

        return app;
    }

    internal record GradeRowDto(
        int SongId,
        string SourcePath,
        string FileName,
        string? Artist,
        string? Title,
        string? Album,
        int Score,
        SongQualityVerdict Verdict,
        string? Summary,
        string? IssuesJson,
        string? EnrichmentStatusAtGrade,
        string? DestinationPathPreview,
        DateTime GradedAtUtc,
        int PromptVersion,
        string? Model,
        DateTime? DismissedAtUtc);

    private record GradeOverviewRowDto(
        int GradeId,
        int SongId,
        string SourcePath,
        int Score,
        SongQualityVerdict Verdict,
        string? IssuesJson,
        string? EnrichmentStatusAtGrade,
        DateTime GradedAtUtc,
        int PromptVersion,
        string? Model,
        DateTime? DismissedAtUtc);

    private readonly record struct ParsedOverviewRow(
        GradeOverviewRowDto Row,
        IReadOnlyList<string> IssueCodes);

    private sealed class GradedSongJoin
    {
        public required SongQualityGrade Grade { get; init; }
        public required SongMetadata Song { get; init; }
    }

    private static async Task<List<GradeOverviewRowDto>> LoadOverviewGradeRowsAsync(MusicHoarderDbContext db, CancellationToken ct)
    {
        return await db.SongQualityGrades.AsNoTracking().LatestPerSong()
            .Join(db.Songs.AsNoTracking().Where(s => s.DeletedAtUtc == null),
                g => g.SongId, s => s.Id,
                (g, s) => new GradeOverviewRowDto(
                    g.Id, s.Id, s.SourcePath,
                    g.Score, g.Verdict, g.IssuesJson,
                    g.EnrichmentStatusAtGrade, g.GradedAtUtc,
                    g.PromptVersion, g.Model, g.DismissedAtUtc))
            .ToListAsync(ct);
    }

    private static string DirectoryOf(string sourcePath)
        => Path.GetDirectoryName(sourcePath)?.Replace('\\', '/') ?? "/";

    private record WorstOffenderResponse
    {
        public WorstOffenderResponse(GradeRowDto r) =>
            (SongId, FileName, SourcePath, Artist, Title, Album, Score, Verdict, Summary,
                Issues, EnrichmentStatusAtGrade, DestinationPathPreview, GradedAtUtc) =
            (r.SongId, r.FileName, r.SourcePath, r.Artist, r.Title, r.Album, r.Score,
                r.Verdict.ToString(), r.Summary, GradingIssueJson.Parse(r.IssuesJson),
                r.EnrichmentStatusAtGrade, r.DestinationPathPreview, r.GradedAtUtc);

        public int SongId { get; }
        public string FileName { get; }
        public string SourcePath { get; }
        public string? Artist { get; }
        public string? Title { get; }
        public string? Album { get; }
        public int Score { get; }
        public string Verdict { get; }
        public string? Summary { get; }
        public List<GradingIssue> Issues { get; }
        public string? EnrichmentStatusAtGrade { get; }
        public string? DestinationPathPreview { get; }
        public DateTime GradedAtUtc { get; }
    }

    private sealed record SongRowResponse : WorstOffenderResponse
    {
        public SongRowResponse(GradeRowDto r, string currentModel) : base(r)
        {
            DismissedAtUtc = r.DismissedAtUtc;
            Bucket = QualityBuckets.Classify(r.EnrichmentStatusAtGrade, r.Verdict).Name();
            IsOutdated = GradeFreshness.IsSongGradeOutdated(r.PromptVersion, r.Model, currentModel);
        }

        public DateTime? DismissedAtUtc { get; }
        public string Bucket { get; }
        public bool IsOutdated { get; }
    }

    private static object ToWorstOffender(GradeRowDto r) => new WorstOffenderResponse(r);

    // The worst-offender shape plus the workbench bucket, for the AI-quality master list.
    private static object ToSongRow(GradeRowDto r, string currentModel) => new SongRowResponse(r, currentModel);

    private static (string Category, int Offset, int PageSize) NormalizeSongsPaging(
        string? category, int skip, int take) =>
        (string.IsNullOrWhiteSpace(category) ? "all" : category.Trim().ToLowerInvariant(),
         Math.Max(skip, 0),
         take <= 0 ? 100 : Math.Min(take, 500));

    // EF Core-translatable mirror of QualityBuckets.Classify and VerdictSeverity.IsAiFlagged.
    // Lowercasing EnrichmentStatusAtGrade matches StringComparison.OrdinalIgnoreCase in both Npgsql and InMemory.
    private static IQueryable<SongQualityGrade> FilterByCategory(
        IQueryable<SongQualityGrade> grades, string category) => category switch
        {
            "flagged" => grades.Where(g =>
                g.EnrichmentStatusAtGrade != null && g.EnrichmentStatusAtGrade.ToLower() == "needsreview"),
            "silent" => grades.Where(g =>
                g.EnrichmentStatusAtGrade != null && g.EnrichmentStatusAtGrade.ToLower() == "matched"
                && (g.Verdict == SongQualityVerdict.Wrong || g.Verdict == SongQualityVerdict.Questionable)),
            "verified" => grades.Where(g =>
                g.EnrichmentStatusAtGrade != null && g.EnrichmentStatusAtGrade.ToLower() == "matched"
                && g.Verdict == SongQualityVerdict.Excellent),
            "wrong" => grades.Where(g => g.Verdict == SongQualityVerdict.Wrong),
            "questionable" => grades.Where(g => g.Verdict == SongQualityVerdict.Questionable),
            "good" => grades.Where(g => g.Verdict == SongQualityVerdict.Good),
            "excellent" => grades.Where(g => g.Verdict == SongQualityVerdict.Excellent),
            "ungradeable" => grades.Where(g => g.Verdict == SongQualityVerdict.Ungradeable),
            "wrong-or-questionable" => grades.Where(g =>
                (g.Verdict == SongQualityVerdict.Wrong || g.Verdict == SongQualityVerdict.Questionable)
                && g.DismissedAtUtc == null),
            _ => grades, // "all" / unknown
        };

    private static IQueryable<GradedSongJoin> BuildFilteredSongsQuery(
        MusicHoarderDbContext db, string normalizedCategory) =>
        FilterByCategory(db.SongQualityGrades.AsNoTracking().LatestPerSong(), normalizedCategory)
            .Join(
                db.Songs.AsNoTracking().Where(s => s.DeletedAtUtc == null),
                g => g.SongId,
                s => s.Id,
                (g, s) => new GradedSongJoin { Grade = g, Song = s });

    // Worst first: Wrong → Questionable → Good → Excellent → Ungradeable (mirrors VerdictSeverity.WorstFirstRank),
    // then lowest score, most recently graded, and grade Id ascending for deterministic multi-page walks.
    internal static IQueryable<GradeRowDto> BuildSongsPageQuery(
        MusicHoarderDbContext db, string? category = null, int skip = 0, int take = 100)
    {
        var (cat, offset, pageSize) = NormalizeSongsPaging(category, skip, take);
        return BuildFilteredSongsQuery(db, cat)
            .OrderBy(x =>
                x.Grade.Verdict == SongQualityVerdict.Wrong ? 0 :
                x.Grade.Verdict == SongQualityVerdict.Questionable ? 1 :
                x.Grade.Verdict == SongQualityVerdict.Good ? 2 :
                x.Grade.Verdict == SongQualityVerdict.Excellent ? 3 : 4)
            .ThenBy(x => x.Grade.Score)
            .ThenByDescending(x => x.Grade.GradedAtUtc)
            .ThenBy(x => x.Grade.Id)
            .Skip(offset)
            .Take(pageSize)
            .Select(x => new GradeRowDto(
                x.Song.Id, x.Song.SourcePath, x.Song.FileName, x.Song.Artist, x.Song.Title, x.Song.Album,
                x.Grade.Score, x.Grade.Verdict, x.Grade.Summary, x.Grade.IssuesJson,
                x.Grade.EnrichmentStatusAtGrade, x.Grade.DestinationPathPreview, x.Grade.GradedAtUtc,
                x.Grade.PromptVersion, x.Grade.Model, x.Grade.DismissedAtUtc));
    }

    private static readonly System.Text.Json.JsonSerializerOptions IssueCountJsonOptions = new(System.Text.Json.JsonSerializerDefaults.Web);

    private sealed class OverviewAndDirectorySqlRow
    {
        public int RowKind { get; init; } // 0 = library summary, 1 = directory rollup
        public string Directory { get; init; } = "";
        public int Graded { get; init; }
        public int ScoredCount { get; init; }
        public long ScoreSum { get; init; }
        public int Excellent { get; init; }
        public int Good { get; init; }
        public int Questionable { get; init; }
        public int Wrong { get; init; }
        public int Ungradeable { get; init; }
        public int WorstRank { get; init; }
        public int FlaggedCount { get; init; }
        public int SilentFailureCount { get; init; }
        public int VerifiedCleanCount { get; init; }
        public int OutdatedCount { get; init; }
        public int AiFlaggedCount { get; init; }
        public string TopIssuesJson { get; init; } = "[]";
    }

    private sealed class DirectoryRollupSqlRow
    {
        public string Directory { get; init; } = "/";
        public int Graded { get; init; }
        public int ScoredCount { get; init; }
        public long ScoreSum { get; init; }
        public int Excellent { get; init; }
        public int Good { get; init; }
        public int Questionable { get; init; }
        public int Wrong { get; init; }
        public int Ungradeable { get; init; }
        public int WorstRank { get; init; }
        public string TopIssuesJson { get; init; } = "[]";
    }

    private static double? ComputeAverageScore(int scoredCount, long scoreSum) =>
        scoredCount > 0 ? Math.Round((double)scoreSum / scoredCount, 1) : null;

    private static SongQualityVerdict VerdictFromWorstFirstRank(int rank) => rank switch
    {
        0 => SongQualityVerdict.Wrong,
        1 => SongQualityVerdict.Questionable,
        2 => SongQualityVerdict.Good,
        3 => SongQualityVerdict.Excellent,
        _ => SongQualityVerdict.Ungradeable,
    };

    private static List<IssueCount> ParseTopIssuesJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "[]")
            return [];
        return System.Text.Json.JsonSerializer.Deserialize<List<IssueCount>>(json, IssueCountJsonOptions) ?? [];
    }

    private static List<object> FormatDirectoryRollups(IEnumerable<DirectoryRollupSqlRow> rows) =>
        rows
            .Select(r => (
                Row: r,
                AverageScore: ComputeAverageScore(r.ScoredCount, r.ScoreSum)))
            .OrderByDescending(x => x.Row.Wrong)
            .ThenBy(x => x.AverageScore ?? 1000d)
            .ThenBy(x => x.Row.Directory, StringComparer.Ordinal)
            .Select(x =>
            {
                var r = x.Row;
                var agg = new QualityAggregate(
                    r.Graded,
                    x.AverageScore,
                    new VerdictBreakdown(r.Excellent, r.Good, r.Questionable, r.Wrong, r.Ungradeable),
                    ParseTopIssuesJson(r.TopIssuesJson));
                return (object)new
                {
                    directory = r.Directory,
                    rollup = QualityEndpointHelpers.AggregateToDto(agg),
                    worstVerdict = VerdictFromWorstFirstRank(r.WorstRank).ToString(),
                    wrongCount = r.Wrong,
                };
            })
            .ToList();

    private static async Task<(OverviewAndDirectorySqlRow Summary, List<DirectoryRollupSqlRow> Directories)> QueryOverviewAndDirectoriesSqlAsync(
        MusicHoarderDbContext db, string currentModel, int maxDirectories, CancellationToken ct)
    {
        const int promptVersion = QualityGradingPrompt.Version;
        const int ungradeable = (int)SongQualityVerdict.Ungradeable;
        const int wrong = (int)SongQualityVerdict.Wrong;
        const int questionable = (int)SongQualityVerdict.Questionable;
        const int good = (int)SongQualityVerdict.Good;
        const int excellent = (int)SongQualityVerdict.Excellent;

        var ownerId = db.CurrentFilterUserId;
        List<OverviewAndDirectorySqlRow> rows;
        if (ownerId is { } filterOwnerId)
        {
            rows = await db.Database
                .SqlQuery<OverviewAndDirectorySqlRow>($"""
                    WITH latest AS (
                        SELECT
                            REPLACE(
                                CASE
                                    WHEN s."SourcePath" = '' THEN '/'
                                    WHEN POSITION('/' IN s."SourcePath") = 0 THEN ''
                                    ELSE COALESCE(NULLIF(LEFT(s."SourcePath", LENGTH(s."SourcePath") - STRPOS(REVERSE(s."SourcePath"), '/')), ''), '/')
                                END,
                                '\', '/'
                            ) AS directory,
                            g."Score",
                            g."Verdict",
                            g."IssuesJson",
                            g."EnrichmentStatusAtGrade",
                            g."PromptVersion",
                            g."Model",
                            g."DismissedAtUtc"
                        FROM "SongQualityGrades" g
                        INNER JOIN "Songs" s ON s."Id" = g."SongId"
                        WHERE s."DeletedAtUtc" IS NULL
                          AND g."OwnerUserId" = {filterOwnerId}
                          AND s."OwnerUserId" = {filterOwnerId}
                          AND NOT EXISTS (
                              SELECT 1 FROM "SongQualityGrades" g2
                              WHERE g2."SongId" = g."SongId"
                                AND g2."OwnerUserId" = {filterOwnerId}
                                AND g2."GradedAtUtc" > g."GradedAtUtc"
                          )
                    ),
                    dir_stats AS (
                        SELECT
                            directory,
                            COUNT(*)::int AS graded,
                            COUNT(*) FILTER (WHERE "Verdict" <> {ungradeable})::int AS scored_count,
                            COALESCE(SUM("Score") FILTER (WHERE "Verdict" <> {ungradeable}), 0)::bigint AS score_sum,
                            COUNT(*) FILTER (WHERE "Verdict" = {excellent})::int AS excellent,
                            COUNT(*) FILTER (WHERE "Verdict" = {good})::int AS good,
                            COUNT(*) FILTER (WHERE "Verdict" = {questionable})::int AS questionable,
                            COUNT(*) FILTER (WHERE "Verdict" = {wrong})::int AS wrong,
                            COUNT(*) FILTER (WHERE "Verdict" = {ungradeable})::int AS ungradeable,
                            MIN(CASE "Verdict"
                                WHEN {wrong} THEN 0
                                WHEN {questionable} THEN 1
                                WHEN {good} THEN 2
                                WHEN {excellent} THEN 3
                                ELSE 4
                            END)::int AS worst_rank,
                            COUNT(*) FILTER (WHERE LOWER("EnrichmentStatusAtGrade") = 'needsreview')::int AS flagged_count,
                            COUNT(*) FILTER (WHERE LOWER("EnrichmentStatusAtGrade") = 'matched' AND "Verdict" IN ({wrong}, {questionable}))::int AS silent_failure_count,
                            COUNT(*) FILTER (WHERE LOWER("EnrichmentStatusAtGrade") = 'matched' AND "Verdict" = {excellent})::int AS verified_clean_count,
                            COUNT(*) FILTER (WHERE "PromptVersion" <> {promptVersion} OR "Model" IS DISTINCT FROM {currentModel})::int AS outdated_count,
                            COUNT(*) FILTER (WHERE "Verdict" IN ({wrong}, {questionable}) AND "DismissedAtUtc" IS NULL)::int AS ai_flagged_count
                        FROM latest
                        GROUP BY directory
                    ),
                    summary AS (
                        SELECT
                            COALESCE(SUM(graded), 0)::int AS graded,
                            COALESCE(SUM(scored_count), 0)::int AS scored_count,
                            COALESCE(SUM(score_sum), 0)::bigint AS score_sum,
                            COALESCE(SUM(excellent), 0)::int AS excellent,
                            COALESCE(SUM(good), 0)::int AS good,
                            COALESCE(SUM(questionable), 0)::int AS questionable,
                            COALESCE(SUM(wrong), 0)::int AS wrong,
                            COALESCE(SUM(ungradeable), 0)::int AS ungradeable,
                            COALESCE(SUM(flagged_count), 0)::int AS flagged_count,
                            COALESCE(SUM(silent_failure_count), 0)::int AS silent_failure_count,
                            COALESCE(SUM(verified_clean_count), 0)::int AS verified_clean_count,
                            COALESCE(SUM(outdated_count), 0)::int AS outdated_count,
                            COALESCE(SUM(ai_flagged_count), 0)::int AS ai_flagged_count
                        FROM dir_stats
                    ),
                    top_dirs AS (
                        SELECT *
                        FROM dir_stats
                        ORDER BY
                            wrong DESC,
                            CASE WHEN scored_count > 0 THEN ROUND(score_sum::numeric / scored_count, 1) ELSE 1000.0 END ASC,
                            directory COLLATE "C" ASC
                        LIMIT {maxDirectories}
                    ),
                    all_dir_issues AS (
                        SELECT
                            l.directory,
                            LOWER(issue.code) AS lower_code,
                            MIN(issue.code COLLATE "C") AS code,
                            COUNT(*)::int AS cnt
                        FROM latest l
                        CROSS JOIN LATERAL (
                            SELECT
                                COALESCE(elem ->> 'code', elem ->> 'Code') AS code
                            FROM json_array_elements(
                                CASE
                                    WHEN LEFT(LTRIM(l."IssuesJson", E' \t\r\n'), 1) = '['
                                     AND pg_input_is_valid(l."IssuesJson", 'json')
                                    THEN l."IssuesJson"::json
                                    ELSE '[]'::json
                                END
                            ) AS elem
                            OFFSET 0
                        ) AS issue
                        WHERE l."IssuesJson" IS NOT NULL
                          AND l."IssuesJson" <> ''
                          AND l."IssuesJson" <> '[]'
                          AND issue.code IS NOT NULL
                          AND BTRIM(issue.code) <> ''
                        GROUP BY l.directory, LOWER(issue.code)
                    ),
                    lib_issue_counts AS (
                        SELECT
                            MIN(code COLLATE "C") AS code,
                            SUM(cnt)::int AS cnt
                        FROM all_dir_issues
                        GROUP BY lower_code
                        ORDER BY cnt DESC, MIN(code COLLATE "C") ASC
                        LIMIT 10
                    ),
                    lib_top_issues AS (
                        SELECT COALESCE(
                            jsonb_agg(
                                jsonb_build_object('code', code, 'count', cnt)
                                ORDER BY cnt DESC, code COLLATE "C" ASC
                            ),
                            '[]'::jsonb
                        )::text AS top_issues_json
                        FROM lib_issue_counts
                    ),
                    ranked_dir_issues AS (
                        SELECT
                            adi.directory,
                            adi.code,
                            adi.cnt,
                            ROW_NUMBER() OVER (
                                PARTITION BY adi.directory
                                ORDER BY adi.cnt DESC, adi.code COLLATE "C" ASC
                            ) AS rn
                        FROM all_dir_issues adi
                        INNER JOIN top_dirs td ON td.directory = adi.directory
                    ),
                    dir_top_issues AS (
                        SELECT
                            directory,
                            COALESCE(
                                jsonb_agg(
                                    jsonb_build_object('code', code, 'count', cnt)
                                    ORDER BY cnt DESC, code COLLATE "C" ASC
                                ),
                                '[]'::jsonb
                            )::text AS top_issues_json
                        FROM ranked_dir_issues
                        WHERE rn <= 10
                        GROUP BY directory
                    )
                    SELECT
                        0 AS "RowKind",
                        '' AS "Directory",
                        s.graded AS "Graded",
                        s.scored_count AS "ScoredCount",
                        s.score_sum AS "ScoreSum",
                        s.excellent AS "Excellent",
                        s.good AS "Good",
                        s.questionable AS "Questionable",
                        s.wrong AS "Wrong",
                        s.ungradeable AS "Ungradeable",
                        0 AS "WorstRank",
                        s.flagged_count AS "FlaggedCount",
                        s.silent_failure_count AS "SilentFailureCount",
                        s.verified_clean_count AS "VerifiedCleanCount",
                        s.outdated_count AS "OutdatedCount",
                        s.ai_flagged_count AS "AiFlaggedCount",
                        t.top_issues_json AS "TopIssuesJson"
                    FROM summary s
                    CROSS JOIN lib_top_issues t
                    UNION ALL
                    SELECT
                        1 AS "RowKind",
                        td.directory AS "Directory",
                        td.graded AS "Graded",
                        td.scored_count AS "ScoredCount",
                        td.score_sum AS "ScoreSum",
                        td.excellent AS "Excellent",
                        td.good AS "Good",
                        td.questionable AS "Questionable",
                        td.wrong AS "Wrong",
                        td.ungradeable AS "Ungradeable",
                        td.worst_rank AS "WorstRank",
                        0 AS "FlaggedCount",
                        0 AS "SilentFailureCount",
                        0 AS "VerifiedCleanCount",
                        0 AS "OutdatedCount",
                        0 AS "AiFlaggedCount",
                        COALESCE(dti.top_issues_json, '[]') AS "TopIssuesJson"
                    FROM top_dirs td
                    LEFT JOIN dir_top_issues dti ON dti.directory = td.directory
                    """)
                .ToListAsync(ct);
        }
        else
        {
            rows = await db.Database
                .SqlQuery<OverviewAndDirectorySqlRow>($"""
                    WITH latest AS (
                        SELECT
                            REPLACE(
                                CASE
                                    WHEN s."SourcePath" = '' THEN '/'
                                    WHEN POSITION('/' IN s."SourcePath") = 0 THEN ''
                                    ELSE COALESCE(NULLIF(LEFT(s."SourcePath", LENGTH(s."SourcePath") - STRPOS(REVERSE(s."SourcePath"), '/')), ''), '/')
                                END,
                                '\', '/'
                            ) AS directory,
                            g."Score",
                            g."Verdict",
                            g."IssuesJson",
                            g."EnrichmentStatusAtGrade",
                            g."PromptVersion",
                            g."Model",
                            g."DismissedAtUtc"
                        FROM "SongQualityGrades" g
                        INNER JOIN "Songs" s ON s."Id" = g."SongId"
                        WHERE s."DeletedAtUtc" IS NULL
                          AND NOT EXISTS (
                              SELECT 1 FROM "SongQualityGrades" g2
                              WHERE g2."SongId" = g."SongId"
                                AND g2."GradedAtUtc" > g."GradedAtUtc"
                          )
                    ),
                    dir_stats AS (
                        SELECT
                            directory,
                            COUNT(*)::int AS graded,
                            COUNT(*) FILTER (WHERE "Verdict" <> {ungradeable})::int AS scored_count,
                            COALESCE(SUM("Score") FILTER (WHERE "Verdict" <> {ungradeable}), 0)::bigint AS score_sum,
                            COUNT(*) FILTER (WHERE "Verdict" = {excellent})::int AS excellent,
                            COUNT(*) FILTER (WHERE "Verdict" = {good})::int AS good,
                            COUNT(*) FILTER (WHERE "Verdict" = {questionable})::int AS questionable,
                            COUNT(*) FILTER (WHERE "Verdict" = {wrong})::int AS wrong,
                            COUNT(*) FILTER (WHERE "Verdict" = {ungradeable})::int AS ungradeable,
                            MIN(CASE "Verdict"
                                WHEN {wrong} THEN 0
                                WHEN {questionable} THEN 1
                                WHEN {good} THEN 2
                                WHEN {excellent} THEN 3
                                ELSE 4
                            END)::int AS worst_rank,
                            COUNT(*) FILTER (WHERE LOWER("EnrichmentStatusAtGrade") = 'needsreview')::int AS flagged_count,
                            COUNT(*) FILTER (WHERE LOWER("EnrichmentStatusAtGrade") = 'matched' AND "Verdict" IN ({wrong}, {questionable}))::int AS silent_failure_count,
                            COUNT(*) FILTER (WHERE LOWER("EnrichmentStatusAtGrade") = 'matched' AND "Verdict" = {excellent})::int AS verified_clean_count,
                            COUNT(*) FILTER (WHERE "PromptVersion" <> {promptVersion} OR "Model" IS DISTINCT FROM {currentModel})::int AS outdated_count,
                            COUNT(*) FILTER (WHERE "Verdict" IN ({wrong}, {questionable}) AND "DismissedAtUtc" IS NULL)::int AS ai_flagged_count
                        FROM latest
                        GROUP BY directory
                    ),
                    summary AS (
                        SELECT
                            COALESCE(SUM(graded), 0)::int AS graded,
                            COALESCE(SUM(scored_count), 0)::int AS scored_count,
                            COALESCE(SUM(score_sum), 0)::bigint AS score_sum,
                            COALESCE(SUM(excellent), 0)::int AS excellent,
                            COALESCE(SUM(good), 0)::int AS good,
                            COALESCE(SUM(questionable), 0)::int AS questionable,
                            COALESCE(SUM(wrong), 0)::int AS wrong,
                            COALESCE(SUM(ungradeable), 0)::int AS ungradeable,
                            COALESCE(SUM(flagged_count), 0)::int AS flagged_count,
                            COALESCE(SUM(silent_failure_count), 0)::int AS silent_failure_count,
                            COALESCE(SUM(verified_clean_count), 0)::int AS verified_clean_count,
                            COALESCE(SUM(outdated_count), 0)::int AS outdated_count,
                            COALESCE(SUM(ai_flagged_count), 0)::int AS ai_flagged_count
                        FROM dir_stats
                    ),
                    top_dirs AS (
                        SELECT *
                        FROM dir_stats
                        ORDER BY
                            wrong DESC,
                            CASE WHEN scored_count > 0 THEN ROUND(score_sum::numeric / scored_count, 1) ELSE 1000.0 END ASC,
                            directory COLLATE "C" ASC
                        LIMIT {maxDirectories}
                    ),
                    all_dir_issues AS (
                        SELECT
                            l.directory,
                            LOWER(issue.code) AS lower_code,
                            MIN(issue.code COLLATE "C") AS code,
                            COUNT(*)::int AS cnt
                        FROM latest l
                        CROSS JOIN LATERAL (
                            SELECT
                                COALESCE(elem ->> 'code', elem ->> 'Code') AS code
                            FROM json_array_elements(
                                CASE
                                    WHEN LEFT(LTRIM(l."IssuesJson", E' \t\r\n'), 1) = '['
                                     AND pg_input_is_valid(l."IssuesJson", 'json')
                                    THEN l."IssuesJson"::json
                                    ELSE '[]'::json
                                END
                            ) AS elem
                            OFFSET 0
                        ) AS issue
                        WHERE l."IssuesJson" IS NOT NULL
                          AND l."IssuesJson" <> ''
                          AND l."IssuesJson" <> '[]'
                          AND issue.code IS NOT NULL
                          AND BTRIM(issue.code) <> ''
                        GROUP BY l.directory, LOWER(issue.code)
                    ),
                    lib_issue_counts AS (
                        SELECT
                            MIN(code COLLATE "C") AS code,
                            SUM(cnt)::int AS cnt
                        FROM all_dir_issues
                        GROUP BY lower_code
                        ORDER BY cnt DESC, MIN(code COLLATE "C") ASC
                        LIMIT 10
                    ),
                    lib_top_issues AS (
                        SELECT COALESCE(
                            jsonb_agg(
                                jsonb_build_object('code', code, 'count', cnt)
                                ORDER BY cnt DESC, code COLLATE "C" ASC
                            ),
                            '[]'::jsonb
                        )::text AS top_issues_json
                        FROM lib_issue_counts
                    ),
                    ranked_dir_issues AS (
                        SELECT
                            adi.directory,
                            adi.code,
                            adi.cnt,
                            ROW_NUMBER() OVER (
                                PARTITION BY adi.directory
                                ORDER BY adi.cnt DESC, adi.code COLLATE "C" ASC
                            ) AS rn
                        FROM all_dir_issues adi
                        INNER JOIN top_dirs td ON td.directory = adi.directory
                    ),
                    dir_top_issues AS (
                        SELECT
                            directory,
                            COALESCE(
                                jsonb_agg(
                                    jsonb_build_object('code', code, 'count', cnt)
                                    ORDER BY cnt DESC, code COLLATE "C" ASC
                                ),
                                '[]'::jsonb
                            )::text AS top_issues_json
                        FROM ranked_dir_issues
                        WHERE rn <= 10
                        GROUP BY directory
                    )
                    SELECT
                        0 AS "RowKind",
                        '' AS "Directory",
                        s.graded AS "Graded",
                        s.scored_count AS "ScoredCount",
                        s.score_sum AS "ScoreSum",
                        s.excellent AS "Excellent",
                        s.good AS "Good",
                        s.questionable AS "Questionable",
                        s.wrong AS "Wrong",
                        s.ungradeable AS "Ungradeable",
                        0 AS "WorstRank",
                        s.flagged_count AS "FlaggedCount",
                        s.silent_failure_count AS "SilentFailureCount",
                        s.verified_clean_count AS "VerifiedCleanCount",
                        s.outdated_count AS "OutdatedCount",
                        s.ai_flagged_count AS "AiFlaggedCount",
                        t.top_issues_json AS "TopIssuesJson"
                    FROM summary s
                    CROSS JOIN lib_top_issues t
                    UNION ALL
                    SELECT
                        1 AS "RowKind",
                        td.directory AS "Directory",
                        td.graded AS "Graded",
                        td.scored_count AS "ScoredCount",
                        td.score_sum AS "ScoreSum",
                        td.excellent AS "Excellent",
                        td.good AS "Good",
                        td.questionable AS "Questionable",
                        td.wrong AS "Wrong",
                        td.ungradeable AS "Ungradeable",
                        td.worst_rank AS "WorstRank",
                        0 AS "FlaggedCount",
                        0 AS "SilentFailureCount",
                        0 AS "VerifiedCleanCount",
                        0 AS "OutdatedCount",
                        0 AS "AiFlaggedCount",
                        COALESCE(dti.top_issues_json, '[]') AS "TopIssuesJson"
                    FROM top_dirs td
                    LEFT JOIN dir_top_issues dti ON dti.directory = td.directory
                    """)
                .ToListAsync(ct);
        }

        OverviewAndDirectorySqlRow? summary = null;
        var dirs = new List<DirectoryRollupSqlRow>(Math.Max(0, rows.Count - 1));
        foreach (var row in rows)
        {
            if (row.RowKind == 0)
            {
                summary = row;
            }
            else
            {
                dirs.Add(new DirectoryRollupSqlRow
                {
                    Directory = row.Directory,
                    Graded = row.Graded,
                    ScoredCount = row.ScoredCount,
                    ScoreSum = row.ScoreSum,
                    Excellent = row.Excellent,
                    Good = row.Good,
                    Questionable = row.Questionable,
                    Wrong = row.Wrong,
                    Ungradeable = row.Ungradeable,
                    WorstRank = row.WorstRank,
                    TopIssuesJson = row.TopIssuesJson,
                });
            }
        }

        return (summary ?? new OverviewAndDirectorySqlRow(), dirs);
    }

    private static async Task<List<object>> LoadDirectoryRollupsSqlAsync(
        MusicHoarderDbContext db, int? maxDirectories, CancellationToken ct)
    {
        const int ungradeable = (int)SongQualityVerdict.Ungradeable;
        const int wrong = (int)SongQualityVerdict.Wrong;
        const int questionable = (int)SongQualityVerdict.Questionable;
        const int good = (int)SongQualityVerdict.Good;
        const int excellent = (int)SongQualityVerdict.Excellent;
        var limit = maxDirectories ?? int.MaxValue;

        var ownerId = db.CurrentFilterUserId;
        List<DirectoryRollupSqlRow> rows;
        if (ownerId is { } filterOwnerId)
        {
            rows = await db.Database
                .SqlQuery<DirectoryRollupSqlRow>($"""
                    WITH latest AS (
                        SELECT
                            REPLACE(
                                CASE
                                    WHEN s."SourcePath" = '' THEN '/'
                                    WHEN POSITION('/' IN s."SourcePath") = 0 THEN ''
                                    ELSE COALESCE(NULLIF(LEFT(s."SourcePath", LENGTH(s."SourcePath") - STRPOS(REVERSE(s."SourcePath"), '/')), ''), '/')
                                END,
                                '\', '/'
                            ) AS directory,
                            g."Score",
                            g."Verdict",
                            g."IssuesJson"
                        FROM "SongQualityGrades" g
                        INNER JOIN "Songs" s ON s."Id" = g."SongId"
                        WHERE s."DeletedAtUtc" IS NULL
                          AND g."OwnerUserId" = {filterOwnerId}
                          AND s."OwnerUserId" = {filterOwnerId}
                          AND NOT EXISTS (
                              SELECT 1 FROM "SongQualityGrades" g2
                              WHERE g2."SongId" = g."SongId"
                                AND g2."OwnerUserId" = {filterOwnerId}
                                AND g2."GradedAtUtc" > g."GradedAtUtc"
                          )
                    ),
                    dir_stats AS (
                        SELECT
                            directory,
                            COUNT(*)::int AS graded,
                            COUNT(*) FILTER (WHERE "Verdict" <> {ungradeable})::int AS scored_count,
                            COALESCE(SUM("Score") FILTER (WHERE "Verdict" <> {ungradeable}), 0)::bigint AS score_sum,
                            COUNT(*) FILTER (WHERE "Verdict" = {excellent})::int AS excellent,
                            COUNT(*) FILTER (WHERE "Verdict" = {good})::int AS good,
                            COUNT(*) FILTER (WHERE "Verdict" = {questionable})::int AS questionable,
                            COUNT(*) FILTER (WHERE "Verdict" = {wrong})::int AS wrong,
                            COUNT(*) FILTER (WHERE "Verdict" = {ungradeable})::int AS ungradeable,
                            MIN(CASE "Verdict"
                                WHEN {wrong} THEN 0
                                WHEN {questionable} THEN 1
                                WHEN {good} THEN 2
                                WHEN {excellent} THEN 3
                                ELSE 4
                            END)::int AS worst_rank
                        FROM latest
                        GROUP BY directory
                    ),
                    top_dirs AS (
                        SELECT *
                        FROM dir_stats
                        ORDER BY
                            wrong DESC,
                            CASE WHEN scored_count > 0 THEN ROUND(score_sum::numeric / scored_count, 1) ELSE 1000.0 END ASC,
                            directory COLLATE "C" ASC
                        LIMIT {limit}
                    ),
                    dir_issue_counts AS (
                        SELECT
                            l.directory,
                            MIN(issue.code COLLATE "C") AS code,
                            COUNT(*)::int AS cnt,
                            ROW_NUMBER() OVER (
                                PARTITION BY l.directory
                                ORDER BY COUNT(*) DESC, MIN(issue.code COLLATE "C") ASC
                            ) AS rn
                        FROM latest l
                        INNER JOIN top_dirs td ON td.directory = l.directory
                        CROSS JOIN LATERAL (
                            SELECT
                                COALESCE(elem ->> 'code', elem ->> 'Code') AS code
                            FROM json_array_elements(
                                CASE
                                    WHEN LEFT(LTRIM(l."IssuesJson", E' \t\r\n'), 1) = '['
                                     AND pg_input_is_valid(l."IssuesJson", 'json')
                                    THEN l."IssuesJson"::json
                                    ELSE '[]'::json
                                END
                            ) AS elem
                            OFFSET 0
                        ) AS issue
                        WHERE l."IssuesJson" IS NOT NULL
                          AND l."IssuesJson" <> ''
                          AND l."IssuesJson" <> '[]'
                          AND issue.code IS NOT NULL
                          AND BTRIM(issue.code) <> ''
                        GROUP BY l.directory, LOWER(issue.code)
                    ),
                    dir_top_issues AS (
                        SELECT
                            directory,
                            COALESCE(
                                jsonb_agg(
                                    jsonb_build_object('code', code, 'count', cnt)
                                    ORDER BY cnt DESC, code COLLATE "C" ASC
                                ),
                                '[]'::jsonb
                            )::text AS top_issues_json
                        FROM dir_issue_counts
                        WHERE rn <= 10
                        GROUP BY directory
                    )
                    SELECT
                        td.directory AS "Directory",
                        td.graded AS "Graded",
                        td.scored_count AS "ScoredCount",
                        td.score_sum AS "ScoreSum",
                        td.excellent AS "Excellent",
                        td.good AS "Good",
                        td.questionable AS "Questionable",
                        td.wrong AS "Wrong",
                        td.ungradeable AS "Ungradeable",
                        td.worst_rank AS "WorstRank",
                        COALESCE(dti.top_issues_json, '[]') AS "TopIssuesJson"
                    FROM top_dirs td
                    LEFT JOIN dir_top_issues dti ON dti.directory = td.directory
                    ORDER BY
                        td.wrong DESC,
                        CASE WHEN td.scored_count > 0 THEN ROUND(td.score_sum::numeric / td.scored_count, 1) ELSE 1000.0 END ASC,
                        td.directory COLLATE "C" ASC
                    """)
                .ToListAsync(ct);
        }
        else
        {
            rows = await db.Database
                .SqlQuery<DirectoryRollupSqlRow>($"""
                    WITH latest AS (
                        SELECT
                            REPLACE(
                                CASE
                                    WHEN s."SourcePath" = '' THEN '/'
                                    WHEN POSITION('/' IN s."SourcePath") = 0 THEN ''
                                    ELSE COALESCE(NULLIF(LEFT(s."SourcePath", LENGTH(s."SourcePath") - STRPOS(REVERSE(s."SourcePath"), '/')), ''), '/')
                                END,
                                '\', '/'
                            ) AS directory,
                            g."Score",
                            g."Verdict",
                            g."IssuesJson"
                        FROM "SongQualityGrades" g
                        INNER JOIN "Songs" s ON s."Id" = g."SongId"
                        WHERE s."DeletedAtUtc" IS NULL
                          AND NOT EXISTS (
                              SELECT 1 FROM "SongQualityGrades" g2
                              WHERE g2."SongId" = g."SongId"
                                AND g2."GradedAtUtc" > g."GradedAtUtc"
                          )
                    ),
                    dir_stats AS (
                        SELECT
                            directory,
                            COUNT(*)::int AS graded,
                            COUNT(*) FILTER (WHERE "Verdict" <> {ungradeable})::int AS scored_count,
                            COALESCE(SUM("Score") FILTER (WHERE "Verdict" <> {ungradeable}), 0)::bigint AS score_sum,
                            COUNT(*) FILTER (WHERE "Verdict" = {excellent})::int AS excellent,
                            COUNT(*) FILTER (WHERE "Verdict" = {good})::int AS good,
                            COUNT(*) FILTER (WHERE "Verdict" = {questionable})::int AS questionable,
                            COUNT(*) FILTER (WHERE "Verdict" = {wrong})::int AS wrong,
                            COUNT(*) FILTER (WHERE "Verdict" = {ungradeable})::int AS ungradeable,
                            MIN(CASE "Verdict"
                                WHEN {wrong} THEN 0
                                WHEN {questionable} THEN 1
                                WHEN {good} THEN 2
                                WHEN {excellent} THEN 3
                                ELSE 4
                            END)::int AS worst_rank
                        FROM latest
                        GROUP BY directory
                    ),
                    top_dirs AS (
                        SELECT *
                        FROM dir_stats
                        ORDER BY
                            wrong DESC,
                            CASE WHEN scored_count > 0 THEN ROUND(score_sum::numeric / scored_count, 1) ELSE 1000.0 END ASC,
                            directory COLLATE "C" ASC
                        LIMIT {limit}
                    ),
                    dir_issue_counts AS (
                        SELECT
                            l.directory,
                            MIN(issue.code COLLATE "C") AS code,
                            COUNT(*)::int AS cnt,
                            ROW_NUMBER() OVER (
                                PARTITION BY l.directory
                                ORDER BY COUNT(*) DESC, MIN(issue.code COLLATE "C") ASC
                            ) AS rn
                        FROM latest l
                        INNER JOIN top_dirs td ON td.directory = l.directory
                        CROSS JOIN LATERAL (
                            SELECT
                                COALESCE(elem ->> 'code', elem ->> 'Code') AS code
                            FROM json_array_elements(
                                CASE
                                    WHEN LEFT(LTRIM(l."IssuesJson", E' \t\r\n'), 1) = '['
                                     AND pg_input_is_valid(l."IssuesJson", 'json')
                                    THEN l."IssuesJson"::json
                                    ELSE '[]'::json
                                END
                            ) AS elem
                            OFFSET 0
                        ) AS issue
                        WHERE l."IssuesJson" IS NOT NULL
                          AND l."IssuesJson" <> ''
                          AND l."IssuesJson" <> '[]'
                          AND issue.code IS NOT NULL
                          AND BTRIM(issue.code) <> ''
                        GROUP BY l.directory, LOWER(issue.code)
                    ),
                    dir_top_issues AS (
                        SELECT
                            directory,
                            COALESCE(
                                jsonb_agg(
                                    jsonb_build_object('code', code, 'count', cnt)
                                    ORDER BY cnt DESC, code COLLATE "C" ASC
                                ),
                                '[]'::jsonb
                            )::text AS top_issues_json
                        FROM dir_issue_counts
                        WHERE rn <= 10
                        GROUP BY directory
                    )
                    SELECT
                        td.directory AS "Directory",
                        td.graded AS "Graded",
                        td.scored_count AS "ScoredCount",
                        td.score_sum AS "ScoreSum",
                        td.excellent AS "Excellent",
                        td.good AS "Good",
                        td.questionable AS "Questionable",
                        td.wrong AS "Wrong",
                        td.ungradeable AS "Ungradeable",
                        td.worst_rank AS "WorstRank",
                        COALESCE(dti.top_issues_json, '[]') AS "TopIssuesJson"
                    FROM top_dirs td
                    LEFT JOIN dir_top_issues dti ON dti.directory = td.directory
                    ORDER BY
                        td.wrong DESC,
                        CASE WHEN td.scored_count > 0 THEN ROUND(td.score_sum::numeric / td.scored_count, 1) ELSE 1000.0 END ASC,
                        td.directory COLLATE "C" ASC
                    """)
                .ToListAsync(ct);
        }

        return FormatDirectoryRollups(rows);
    }

    internal static async Task<IResult> GetOverview(
        MusicHoarderDbContext db, IOptionsMonitor<QualityGradingOptions> options, CancellationToken ct)
    {
        var currentModel = options.CurrentValue.Model;

        var gradeableTotal = await db.Songs.AsNoTracking()
            .Where(s => s.DeletedAtUtc == null && !s.IsDuplicate && GradeableStatuses.Contains(s.EnrichmentStatus))
            .CountAsync(ct);

        QualityAggregate agg;
        int flagged, silent, verified, outdatedCount, aiFlaggedCount;
        List<object> worst;
        List<object> directories;

        if (db.Database.IsRelational())
        {
            var (summary, dirRows) = await QueryOverviewAndDirectoriesSqlAsync(db, currentModel, maxDirectories: 200, ct);
            agg = new QualityAggregate(
                summary.Graded,
                ComputeAverageScore(summary.ScoredCount, summary.ScoreSum),
                new VerdictBreakdown(summary.Excellent, summary.Good, summary.Questionable, summary.Wrong, summary.Ungradeable),
                ParseTopIssuesJson(summary.TopIssuesJson));
            flagged = summary.FlaggedCount;
            silent = summary.SilentFailureCount;
            verified = summary.VerifiedCleanCount;
            outdatedCount = summary.OutdatedCount;
            aiFlaggedCount = summary.AiFlaggedCount;

            worst = summary.Graded == 0
                ? []
                : (await BuildSongsPageQuery(db, "all", skip: 0, take: 50).ToListAsync(ct))
                    .Select(ToWorstOffender)
                    .ToList();

            directories = summary.Graded == 0
                ? []
                : FormatDirectoryRollups(dirRows);
        }
        else
        {
            var rawRows = await LoadOverviewGradeRowsAsync(db, ct);

            // Parse IssuesJson once per graded row and reuse the codes across library + directory rollups.
            var parsedRows = new ParsedOverviewRow[rawRows.Count];
            var rollupRows = new QualityRollup.PreParsedGradeRow[rawRows.Count];
            flagged = 0;
            silent = 0;
            verified = 0;
            outdatedCount = 0;
            aiFlaggedCount = 0;

            for (var i = 0; i < rawRows.Count; i++)
            {
                var r = rawRows[i];
                var codes = GradingIssueJson.ParseCodes(r.IssuesJson);
                parsedRows[i] = new ParsedOverviewRow(r, codes);
                rollupRows[i] = new QualityRollup.PreParsedGradeRow(r.Verdict, r.Score, codes);

                switch (QualityBuckets.Classify(r.EnrichmentStatusAtGrade, r.Verdict))
                {
                    case QualityBucket.Flagged: flagged++; break;
                    case QualityBucket.Silent: silent++; break;
                    case QualityBucket.Verified: verified++; break;
                }

                if (GradeFreshness.IsSongGradeOutdated(r.PromptVersion, r.Model, currentModel))
                    outdatedCount++;
                if (VerdictSeverity.IsAiFlagged(r.Verdict) && r.DismissedAtUtc is null)
                    aiFlaggedCount++;
            }

            agg = QualityRollup.AggregatePreParsed(rollupRows);

            worst = rawRows.Count == 0
                ? []
                : (await BuildSongsPageQuery(db, "all", skip: 0, take: 50).ToListAsync(ct))
                    .Select(ToWorstOffender)
                    .ToList();

            directories = BuildDirectoryRollups(parsedRows).Take(200).ToList();
        }

        return Results.Ok(new
        {
            gradeableTotal,
            coverage = gradeableTotal == 0 ? 0d : Math.Round((double)agg.Graded / gradeableTotal, 3),
            library = QualityEndpointHelpers.AggregateToDto(agg),
            flaggedCount = flagged,
            silentFailureCount = silent,
            verifiedCleanCount = verified,
            outdatedCount,
            aiFlaggedCount,
            worstOffenders = worst,
            directories,
        });
    }

    /// <summary>
    /// Graded songs for the AI-quality workbench master list, filtered by <paramref name="category"/>
    /// (flagged / silent / verified, a verdict bucket, "wrong-or-questionable", or "all"), ordered
    /// worst-first, paged.
    /// </summary>
    // category/skip/take are optional with defaults — minimal API treats a non-nullable `int`
    // query param as REQUIRED and 400s when it's absent, so they must have defaults here.
    internal static async Task<IResult> GetSongs(
        MusicHoarderDbContext db,
        IOptionsMonitor<QualityGradingOptions> options,
        CancellationToken ct,
        string? category = null,
        int skip = 0,
        int take = 100)
    {
        var (cat, offset, pageSize) = NormalizeSongsPaging(category, skip, take);
        var currentModel = options.CurrentValue.Model;

        var total = await BuildFilteredSongsQuery(db, cat).CountAsync(ct);
        if (total == 0 || offset >= total)
            return Results.Ok(new { total, skip = offset, take = pageSize, items = new List<object>() });

        var pageRows = await BuildSongsPageQuery(db, cat, offset, pageSize).ToListAsync(ct);
        var items = pageRows.Select(r => ToSongRow(r, currentModel)).ToList();

        return Results.Ok(new { total, skip = offset, take = pageSize, items });
    }

    private static IEnumerable<object> BuildDirectoryRollups(IEnumerable<ParsedOverviewRow> rows)
    {
        return rows
            .GroupBy(r => DirectoryOf(r.Row.SourcePath))
            .Select(grp =>
            {
                var agg = QualityRollup.AggregatePreParsed(
                    grp.Select(r => new QualityRollup.PreParsedGradeRow(r.Row.Verdict, r.Row.Score, r.IssueCodes)));
                var worstInDir = VerdictSeverity.WorstOf(grp.Select(r => r.Row.Verdict));
                return (
                    directory: grp.Key,
                    agg,
                    worstVerdict: worstInDir,
                    wrongCount: agg.Verdicts.Wrong);
            })
            // Surface the most problematic directories first: most wrong tracks, then lowest average.
            .OrderByDescending(d => d.wrongCount)
            .ThenBy(d => d.agg.AverageScore ?? 1000d)
            .ThenBy(d => d.directory, StringComparer.Ordinal)
            .Select(d => (object)new
            {
                directory = d.directory,
                rollup = QualityEndpointHelpers.AggregateToDto(d.agg),
                worstVerdict = d.worstVerdict.ToString(),
                wrongCount = d.wrongCount,
            });
    }

    internal static async Task<IResult> GetDirectories(MusicHoarderDbContext db, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            var directories = await LoadDirectoryRollupsSqlAsync(db, maxDirectories: null, ct);
            return Results.Ok(new { directories });
        }

        var rawRows = await LoadOverviewGradeRowsAsync(db, ct);
        var parsed = rawRows.Select(r => new ParsedOverviewRow(r, GradingIssueJson.ParseCodes(r.IssuesJson)));
        return Results.Ok(new { directories = BuildDirectoryRollups(parsed).ToList() });
    }

    private static async Task<IResult> GetSongGrade(
        int id, MusicHoarderDbContext db, IOptionsMonitor<QualityGradingOptions> options, CancellationToken ct)
    {
        var grade = await db.SongQualityGrades
            .Where(g => g.SongId == id)
            .OrderByDescending(g => g.GradedAtUtc)
            .FirstOrDefaultAsync(ct);

        if (grade is null)
            return Results.Ok(new { songId = id, graded = false });

        var historyCount = await db.SongQualityGrades.CountAsync(g => g.SongId == id, ct);

        return Results.Ok(new
        {
            songId = id,
            graded = true,
            score = grade.Score,
            verdict = grade.Verdict.ToString(),
            summary = grade.Summary,
            issues = GradingIssueJson.Parse(grade.IssuesJson),
            model = grade.Model,
            promptVersion = grade.PromptVersion,
            enrichmentStatusAtGrade = grade.EnrichmentStatusAtGrade,
            destinationPathPreview = grade.DestinationPathPreview,
            durationMs = grade.DurationMs,
            gradedAtUtc = grade.GradedAtUtc,
            dismissedAtUtc = grade.DismissedAtUtc,
            isOutdated = GradeFreshness.IsSongGradeOutdated(grade.PromptVersion, grade.Model, options.CurrentValue.Model),
            historyCount,
        });
    }

    internal static Task<IResult> DismissSongGrade(
        int id, MusicHoarderDbContext db, CancellationToken ct) =>
        SetSongGradeDismissalAsync(id, dismiss: true, db, ct);

    internal static Task<IResult> UndismissSongGrade(
        int id, MusicHoarderDbContext db, CancellationToken ct) =>
        SetSongGradeDismissalAsync(id, dismiss: false, db, ct);

    private static async Task<IResult> SetSongGradeDismissalAsync(
        int id, bool dismiss, MusicHoarderDbContext db, CancellationToken ct)
    {
        var exists = await db.Songs.AnyAsync(s => s.Id == id && s.DeletedAtUtc == null, ct);
        if (!exists)
            return Results.NotFound(new { message = $"Song {id} not found." });

        var grade = await db.SongQualityGrades
            .Where(g => g.SongId == id)
            .OrderByDescending(g => g.GradedAtUtc)
            .ThenByDescending(g => g.Id)
            .FirstOrDefaultAsync(ct);

        if (grade is null)
            return Results.NotFound(new { message = $"No AI quality grade found for song {id}." });

        if (dismiss)
            grade.DismissedAtUtc ??= DateTime.UtcNow;
        else
            grade.DismissedAtUtc = null;

        await db.SaveChangesAsync(ct);

        return Results.Ok(new
        {
            songId = id,
            gradeId = grade.Id,
            dismissedAtUtc = grade.DismissedAtUtc,
        });
    }

    internal static async Task<IResult> GradeSong(
        int id, MusicHoarderDbContext db, IQualityGradingService grader,
        IOptionsMonitor<QualityGradingOptions> options, IRuntimeSettingsService runtimeSettings,
        CancellationToken ct)
    {
        if (!options.CurrentValue.HasCredentials)
            return QualityEndpointHelpers.NotConfiguredProblem();
        if (!(await runtimeSettings.GetAsync(ct)).QualityGradingEnabled)
            return QualityEndpointHelpers.GradingDisabledProblem("songs");

        // Ownership check via the filtered context — a cross-tenant id 404s here before grading, and
        // so does a song outside the library owner's, which the grader never grades.
        var exists = await db.Songs.OnlyLibraryOwner().AnyAsync(s => s.Id == id && s.DeletedAtUtc == null, ct);
        if (!exists)
            return Results.NotFound(new { message = $"Song {id} not found." });

        var result = await grader.GradeSongAsync(id, force: true, ct);

        if (result.Outcome == GradeOutcome.NotConfigured)
            return QualityEndpointHelpers.NotConfiguredProblem();

        if (result.Outcome is GradeOutcome.Failed)
            return Results.Problem(
                title: "Grading failed", detail: result.Error, statusCode: 502,
                extensions: new Dictionary<string, object?> { ["errorCode"] = result.ErrorCode });

        var g = result.Grade;
        return Results.Ok(new
        {
            songId = id,
            outcome = result.Outcome.ToString(),
            score = g?.Score,
            verdict = g?.Verdict.ToString(),
            summary = g?.Summary,
            issues = GradingIssueJson.Parse(g?.IssuesJson),
            model = g?.Model,
            destinationPathPreview = g?.DestinationPathPreview,
            durationMs = g?.DurationMs,
            gradedAtUtc = g?.GradedAtUtc,
        });
    }

    internal static async Task<IResult> GradeAll(
        MusicHoarderDbContext db, QualityGradingChannel channel,
        IOptionsMonitor<QualityGradingOptions> options, IRuntimeSettingsService runtimeSettings,
        CancellationToken ct)
    {
        if (!options.CurrentValue.HasCredentials)
            return QualityEndpointHelpers.NotConfiguredProblem();
        if (!(await runtimeSettings.GetAsync(ct)).QualityGradingEnabled)
            return QualityEndpointHelpers.GradingDisabledProblem("songs");

        var ids = await db.Songs
            .OnlyLibraryOwner()
            .Where(s => s.DeletedAtUtc == null && !s.IsDuplicate && GradeableStatuses.Contains(s.EnrichmentStatus))
            .Select(s => s.Id)
            .ToListAsync(ct);

        channel.EnqueueRange(ids, force: false);
        return Results.Ok(new { enqueued = ids.Count });
    }

    internal static async Task<IResult> GradeOutdated(
        MusicHoarderDbContext db, QualityGradingChannel channel,
        IOptionsMonitor<QualityGradingOptions> options, IRuntimeSettingsService runtimeSettings,
        CancellationToken ct)
    {
        if (!options.CurrentValue.HasCredentials)
            return QualityEndpointHelpers.NotConfiguredProblem();
        if (!(await runtimeSettings.GetAsync(ct)).QualityGradingEnabled)
            return QualityEndpointHelpers.GradingDisabledProblem("songs");

        var currentModel = options.CurrentValue.Model;

        // Songs whose latest grade is outdated (prompt version or model changed). force:false is fine —
        // the grader's own staleness check still re-grades on a version/model mismatch.
        var ids = await db.SongQualityGrades.LatestPerSong()
            .WhereOutdated(currentModel)
            .Join(
                db.Songs.OnlyLibraryOwner().Where(s => s.DeletedAtUtc == null && !s.IsDuplicate
                    && GradeableStatuses.Contains(s.EnrichmentStatus)),
                g => g.SongId, s => s.Id, (g, s) => s.Id)
            .ToListAsync(ct);

        channel.EnqueueRange(ids, force: false);
        return Results.Ok(new { enqueued = ids.Count });
    }

    internal record GradeDirectoryRequest(string Path);

    internal static async Task<IResult> GradeDirectory(
        GradeDirectoryRequest request, MusicHoarderDbContext db, QualityGradingChannel channel,
        IOptionsMonitor<QualityGradingOptions> options, IRuntimeSettingsService runtimeSettings,
        CancellationToken ct)
    {
        if (!options.CurrentValue.HasCredentials)
            return QualityEndpointHelpers.NotConfiguredProblem();
        if (!(await runtimeSettings.GetAsync(ct)).QualityGradingEnabled)
            return QualityEndpointHelpers.GradingDisabledProblem("songs");

        if (string.IsNullOrWhiteSpace(request.Path))
            return Results.BadRequest(new { message = "path is required." });

        var ids = await db.Songs
            .OnlyLibraryOwner()
            .Where(s => s.DeletedAtUtc == null && !s.IsDuplicate
                && GradeableStatuses.Contains(s.EnrichmentStatus)
                && s.SourcePath.StartsWith(request.Path))
            .Select(s => s.Id)
            .ToListAsync(ct);

        channel.EnqueueRange(ids, force: false);
        return Results.Ok(new { enqueued = ids.Count, path = request.Path });
    }

    internal static Task<IResult> GetProgress(
        QualityGradingProgressTracker tracker, IOptionsMonitor<QualityGradingOptions> options,
        IRuntimeSettingsService runtimeSettings, CancellationToken ct) =>
        QualityEndpointHelpers.GetProgressAsync(tracker, options, runtimeSettings, ct);

    // --- Export ---

    private const int ExportChunkSize = 500;

    private static async Task<object?> BuildExportItemAsync(
        int songId, MusicHoarderDbContext db, IQualityDossierFactory factory, CancellationToken ct)
    {
        var song = await db.Songs
            .AsNoTracking()
            .Include(s => s.ProviderAttempts)
            .FirstOrDefaultAsync(s => s.Id == songId && s.DeletedAtUtc == null, ct);
        if (song is null) return null;

        var changes = await db.SongMetadataChanges
            .AsNoTracking()
            .Where(c => c.SongId == songId)
            .ToListAsync(ct);
        var dossier = factory.Build(song, changes);

        var grade = await db.SongQualityGrades
            .AsNoTracking()
            .Where(g => g.SongId == songId)
            .OrderByDescending(g => g.GradedAtUtc)
            .ThenByDescending(g => g.Id)
            .FirstOrDefaultAsync(ct);

        return new { dossier, grade = GradeExport(grade) };
    }

    private static async Task<List<object>> BuildExportItemsAsync(
        IReadOnlyList<int> songIds, MusicHoarderDbContext db, IQualityDossierFactory factory, CancellationToken ct)
    {
        if (songIds.Count == 0)
            return [];

        var items = new List<object>(songIds.Count);
        foreach (var chunk in songIds.Chunk(ExportChunkSize))
        {
            var songs = await db.Songs
                .AsNoTracking()
                .Include(s => s.ProviderAttempts)
                .Where(s => chunk.Contains(s.Id) && s.DeletedAtUtc == null)
                .ToDictionaryAsync(s => s.Id, ct);

            if (songs.Count == 0)
                continue;

            var changes = await db.SongMetadataChanges
                .AsNoTracking()
                .Where(c => chunk.Contains(c.SongId))
                .ToListAsync(ct);

            var changesBySong = changes
                .GroupBy(c => c.SongId)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<SongMetadataChange>)g.ToList());

            var latestGrades = await db.SongQualityGrades
                .AsNoTracking()
                .Where(g => chunk.Contains(g.SongId))
                .LatestPerSong()
                .ToListAsync(ct);

            // LatestPerSong() can return multiple rows per song when two grades tie on GradedAtUtc;
            // resolve ties deterministically by picking the highest Id.
            var gradeBySong = new Dictionary<int, SongQualityGrade>(latestGrades.Count);
            foreach (var grade in latestGrades)
            {
                if (!gradeBySong.TryGetValue(grade.SongId, out var existing) || grade.Id > existing.Id)
                    gradeBySong[grade.SongId] = grade;
            }

            foreach (var songId in chunk)
            {
                if (!songs.TryGetValue(songId, out var song))
                    continue;

                var songChanges = changesBySong.GetValueOrDefault(songId) ?? [];
                var dossier = factory.Build(song, songChanges);
                gradeBySong.TryGetValue(songId, out var grade);
                items.Add(new { dossier, grade = GradeExport(grade) });
            }
        }

        return items;
    }

    private static object? GradeExport(SongQualityGrade? g) => g is null ? null : new
    {
        score = g.Score,
        verdict = g.Verdict.ToString(),
        summary = g.Summary,
        issues = GradingIssueJson.Parse(g.IssuesJson),
        model = g.Model,
        promptVersion = g.PromptVersion,
        enrichmentStatusAtGrade = g.EnrichmentStatusAtGrade,
        destinationPathPreview = g.DestinationPathPreview,
        gradedAtUtc = g.GradedAtUtc,
    };

    internal static async Task<IResult> ExportSong(
        int id, MusicHoarderDbContext db, IQualityDossierFactory factory, CancellationToken ct)
    {
        var item = await BuildExportItemAsync(id, db, factory, ct);
        if (item is null) return Results.NotFound(new { message = $"Song {id} not found." });
        return Results.Ok(item);
    }

    internal static async Task<IResult> ExportDirectory(
        string path, MusicHoarderDbContext db, IQualityDossierFactory factory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Results.BadRequest(new { message = "path query parameter is required." });

        var ids = await db.Songs
            .AsNoTracking()
            .Where(s => s.DeletedAtUtc == null && s.SourcePath.StartsWith(path))
            .OrderBy(s => s.SourcePath)
            .Select(s => s.Id)
            .ToListAsync(ct);

        var items = await BuildExportItemsAsync(ids, db, factory, ct);

        return Results.Ok(new
        {
            generatedAtUtc = DateTime.UtcNow,
            scope = "directory",
            path,
            count = items.Count,
            items,
        });
    }

    internal static async Task<IResult> ExportLibrary(
        MusicHoarderDbContext db, IQualityDossierFactory factory, CancellationToken ct)
    {
        var ids = await db.Songs
            .AsNoTracking()
            .Where(s => s.DeletedAtUtc == null)
            .OrderBy(s => s.SourcePath)
            .Select(s => s.Id)
            .ToListAsync(ct);

        var items = await BuildExportItemsAsync(ids, db, factory, ct);

        return Results.Ok(new
        {
            generatedAtUtc = DateTime.UtcNow,
            scope = "library",
            count = items.Count,
            items,
        });
    }
}
