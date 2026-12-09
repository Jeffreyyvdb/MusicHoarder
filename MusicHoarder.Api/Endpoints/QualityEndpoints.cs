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

    private record GradeRowDto(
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

    private static async Task<List<GradeRowDto>> LoadGradeRowsAsync(MusicHoarderDbContext db, CancellationToken ct)
    {
        return await db.SongQualityGrades.AsNoTracking().LatestPerSong()
            .Join(db.Songs.AsNoTracking().Where(s => s.DeletedAtUtc == null),
                g => g.SongId, s => s.Id,
                (g, s) => new GradeRowDto(
                    s.Id, s.SourcePath, s.FileName, s.Artist, s.Title, s.Album,
                    g.Score, g.Verdict, g.Summary, g.IssuesJson,
                    g.EnrichmentStatusAtGrade, g.DestinationPathPreview, g.GradedAtUtc,
                    g.PromptVersion, g.Model, g.DismissedAtUtc))
            .ToListAsync(ct);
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

    private static object ToWorstOffender(GradeRowDto r) => new
    {
        songId = r.SongId,
        fileName = r.FileName,
        sourcePath = r.SourcePath,
        artist = r.Artist,
        title = r.Title,
        album = r.Album,
        score = r.Score,
        verdict = r.Verdict.ToString(),
        summary = r.Summary,
        issues = GradingIssueJson.Parse(r.IssuesJson),
        enrichmentStatusAtGrade = r.EnrichmentStatusAtGrade,
        destinationPathPreview = r.DestinationPathPreview,
        gradedAtUtc = r.GradedAtUtc,
    };

    // The worst-offender shape plus the workbench bucket, for the AI-quality master list.
    private static object ToSongRow(GradeRowDto r, string currentModel) => new
    {
        songId = r.SongId,
        fileName = r.FileName,
        sourcePath = r.SourcePath,
        artist = r.Artist,
        title = r.Title,
        album = r.Album,
        score = r.Score,
        verdict = r.Verdict.ToString(),
        summary = r.Summary,
        issues = GradingIssueJson.Parse(r.IssuesJson),
        enrichmentStatusAtGrade = r.EnrichmentStatusAtGrade,
        destinationPathPreview = r.DestinationPathPreview,
        gradedAtUtc = r.GradedAtUtc,
        dismissedAtUtc = r.DismissedAtUtc,
        bucket = QualityBuckets.Classify(r.EnrichmentStatusAtGrade, r.Verdict).Name(),
        isOutdated = GradeFreshness.IsSongGradeOutdated(r.PromptVersion, r.Model, currentModel),
    };

    // Maps the `category` query value to a predicate over the latest grade rows.
    private static bool MatchesCategory(GradeRowDto r, string category) => category switch
    {
        "flagged" => QualityBuckets.Classify(r.EnrichmentStatusAtGrade, r.Verdict) == QualityBucket.Flagged,
        "silent" => QualityBuckets.Classify(r.EnrichmentStatusAtGrade, r.Verdict) == QualityBucket.Silent,
        "verified" => QualityBuckets.Classify(r.EnrichmentStatusAtGrade, r.Verdict) == QualityBucket.Verified,
        "wrong" => r.Verdict == SongQualityVerdict.Wrong,
        "questionable" => r.Verdict == SongQualityVerdict.Questionable,
        "good" => r.Verdict == SongQualityVerdict.Good,
        "excellent" => r.Verdict == SongQualityVerdict.Excellent,
        "ungradeable" => r.Verdict == SongQualityVerdict.Ungradeable,
        "wrong-or-questionable" => VerdictSeverity.IsAiFlagged(r.Verdict) && r.DismissedAtUtc is null,
        _ => true, // "all" / unknown
    };

    // Worst first: Wrong → Questionable → Good → Excellent → Ungradeable (see VerdictSeverity), then
    // lowest score, then most recently graded.
    private static IOrderedEnumerable<GradeRowDto> OrderWorstFirst(IEnumerable<GradeRowDto> rows) => rows
        .OrderBy(r => VerdictSeverity.WorstFirstRank(r.Verdict))
        .ThenBy(r => r.Score)
        .ThenByDescending(r => r.GradedAtUtc);

    private static object AggregateToDto(QualityAggregate agg) => new
    {
        graded = agg.Graded,
        averageScore = agg.AverageScore,
        verdicts = new
        {
            excellent = agg.Verdicts.Excellent,
            good = agg.Verdicts.Good,
            questionable = agg.Verdicts.Questionable,
            wrong = agg.Verdicts.Wrong,
            ungradeable = agg.Verdicts.Ungradeable,
        },
        topIssues = agg.TopIssues.Select(i => new { code = i.Code, count = i.Count }),
    };

    internal static async Task<IResult> GetOverview(
        MusicHoarderDbContext db, IOptionsMonitor<QualityGradingOptions> options, CancellationToken ct)
    {
        var rawRows = await LoadOverviewGradeRowsAsync(db, ct);
        var currentModel = options.CurrentValue.Model;

        var gradeableTotal = await db.Songs.AsNoTracking()
            .Where(s => s.DeletedAtUtc == null && !s.IsDuplicate && GradeableStatuses.Contains(s.EnrichmentStatus))
            .CountAsync(ct);

        // Parse IssuesJson once per graded row and reuse the codes across library + directory rollups.
        var parsedRows = new ParsedOverviewRow[rawRows.Count];
        var rollupRows = new QualityRollup.PreParsedGradeRow[rawRows.Count];
        int flagged = 0, silent = 0, verified = 0, outdatedCount = 0, aiFlaggedCount = 0;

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

        var agg = QualityRollup.AggregatePreParsed(rollupRows);

        var worstHead = rawRows
            .OrderBy(r => VerdictSeverity.WorstFirstRank(r.Verdict))
            .ThenBy(r => r.Score)
            .ThenByDescending(r => r.GradedAtUtc)
            .Take(50)
            .ToList();

        List<object> worst;
        if (worstHead.Count == 0)
        {
            worst = [];
        }
        else
        {
            var worstGradeIds = worstHead.Select(r => r.GradeId).ToList();
            // Key by GradeId (primary key) rather than SongId: LatestPerSong() can return multiple
            // grades for one song if they tie on GradedAtUtc.
            var worstDetails = await db.SongQualityGrades.AsNoTracking()
                .Where(g => worstGradeIds.Contains(g.Id))
                .Join(db.Songs.AsNoTracking(),
                    g => g.SongId, s => s.Id,
                    (g, s) => new
                    {
                        GradeId = g.Id,
                        Row = new GradeRowDto(
                            s.Id, s.SourcePath, s.FileName, s.Artist, s.Title, s.Album,
                            g.Score, g.Verdict, g.Summary, g.IssuesJson,
                            g.EnrichmentStatusAtGrade, g.DestinationPathPreview, g.GradedAtUtc,
                            g.PromptVersion, g.Model, g.DismissedAtUtc),
                    })
                .ToDictionaryAsync(x => x.GradeId, x => x.Row, ct);

            worst = new List<object>(worstHead.Count);
            foreach (var r in worstHead)
            {
                if (worstDetails.TryGetValue(r.GradeId, out var detail))
                    worst.Add(ToWorstOffender(detail));
            }
        }

        var directories = BuildDirectoryRollups(parsedRows).Take(200).ToList();

        return Results.Ok(new
        {
            gradeableTotal,
            coverage = gradeableTotal == 0 ? 0d : Math.Round((double)rawRows.Count / gradeableTotal, 3),
            library = AggregateToDto(agg),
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
        var cat = string.IsNullOrWhiteSpace(category) ? "all" : category.Trim().ToLowerInvariant();
        var pageSize = take <= 0 ? 100 : Math.Min(take, 500);
        var offset = Math.Max(skip, 0);
        var currentModel = options.CurrentValue.Model;

        var rows = await LoadGradeRowsAsync(db, ct);

        var filtered = OrderWorstFirst(rows.Where(r => MatchesCategory(r, cat))).ToList();

        var items = filtered.Skip(offset).Take(pageSize).Select(r => ToSongRow(r, currentModel)).ToList();

        return Results.Ok(new { total = filtered.Count, skip = offset, take = pageSize, items });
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
            .Select(d => (object)new
            {
                directory = d.directory,
                rollup = AggregateToDto(d.agg),
                worstVerdict = d.worstVerdict.ToString(),
                wrongCount = d.wrongCount,
            });
    }

    private static async Task<IResult> GetDirectories(MusicHoarderDbContext db, CancellationToken ct)
    {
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

    internal static async Task<IResult> DismissSongGrade(
        int id, MusicHoarderDbContext db, CancellationToken ct)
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

        grade.DismissedAtUtc ??= DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return Results.Ok(new
        {
            songId = id,
            gradeId = grade.Id,
            dismissedAtUtc = grade.DismissedAtUtc,
        });
    }

    internal static async Task<IResult> UndismissSongGrade(
        int id, MusicHoarderDbContext db, CancellationToken ct)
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
            return NotConfiguredProblem();
        if (!(await runtimeSettings.GetAsync(ct)).QualityGradingEnabled)
            return GradingDisabledProblem();

        // Ownership check via the filtered context — a cross-tenant id 404s here before grading, and
        // so does a song outside the library owner's, which the grader never grades.
        var exists = await db.Songs.OnlyLibraryOwner().AnyAsync(s => s.Id == id && s.DeletedAtUtc == null, ct);
        if (!exists)
            return Results.NotFound(new { message = $"Song {id} not found." });

        var result = await grader.GradeSongAsync(id, force: true, ct);

        if (result.Outcome == GradeOutcome.NotConfigured)
            return NotConfiguredProblem();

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
            return NotConfiguredProblem();
        if (!(await runtimeSettings.GetAsync(ct)).QualityGradingEnabled)
            return GradingDisabledProblem();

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
            return NotConfiguredProblem();
        if (!(await runtimeSettings.GetAsync(ct)).QualityGradingEnabled)
            return GradingDisabledProblem();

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
            return NotConfiguredProblem();
        if (!(await runtimeSettings.GetAsync(ct)).QualityGradingEnabled)
            return GradingDisabledProblem();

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

    private static async Task<IResult> GetProgress(
        QualityGradingProgressTracker tracker, IOptionsMonitor<QualityGradingOptions> options,
        IRuntimeSettingsService runtimeSettings, CancellationToken ct)
    {
        var configured = options.CurrentValue.HasCredentials;
        var enabled = (await runtimeSettings.GetAsync(ct)).QualityGradingEnabled;
        var err = tracker.GetLastError();
        // Suppress the error surface entirely while grading is disabled, so turning it off in
        // Settings makes the failure banners disappear.
        object? lastError = enabled && err is not null
            ? new { code = err.Code, message = err.Message, atUtc = err.AtUtc }
            : null;

        var state = tracker.GetCurrent();
        if (state is null)
            return Results.Ok(new { active = false, aiGradingConfigured = configured, aiGradingEnabled = enabled, lastError });

        return Results.Ok(new
        {
            active = !state.IsComplete,
            aiGradingConfigured = configured,
            aiGradingEnabled = enabled,
            lastError,
            runId = state.RunId,
            total = state.Total,
            processed = state.Processed,
            graded = state.Graded,
            skipped = state.Skipped,
            failed = state.Failed,
            isComplete = state.IsComplete,
            startedAt = state.StartedAt,
            completedAt = state.CompletedAt,
        });
    }

    private static IResult NotConfiguredProblem() =>
        Results.Problem(
            title: "AI grading not configured",
            detail: "Set QualityGrading:ApiKey (and optionally BaseUrl/Model) to enable grading.",
            statusCode: StatusCodes.Status503ServiceUnavailable);

    private static IResult GradingDisabledProblem() =>
        Results.Problem(
            title: "AI grading disabled",
            detail: "AI quality grading is turned off in Settings. Enable it to grade songs.",
            statusCode: StatusCodes.Status503ServiceUnavailable);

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
