using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Quality;
using MusicHoarder.Api.Settings;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// AI grading for album reconciliations — does the canonical album we linked actually match the
/// user's local files? Mirrors <see cref="QualityEndpoints"/>; per-album routes are keyed by
/// artist+album (normalized to the canonical album, like the tracklist route).
/// </summary>
public static class AlbumQualityEndpoints
{
    public static IEndpointRouteBuilder MapAlbumQualityEndpoints(this IEndpointRouteBuilder app)
    {
        // The demo account may read the overview: grades are per user, and the coverage total is
        // counted through the caller's own songs (CountGradeableAsync). Every other route stays admin-only.
        app.MapGet("/api/albums/quality/overview", GetOverview)
            .WithName("GetAlbumQualityOverview")
            .WithSummary("Library-wide album-reconciliation grade rollup: verdict counts, average score, worst-offender albums.")
            .WithTags("Quality").RequireAdmin().AllowDemoRead();

        app.MapPost("/api/albums/quality/grade", GradeAlbum)
            .WithName("GradeAlbumQuality")
            .WithSummary("Grade one album now (forces a fresh LLM call).")
            .WithTags("Quality").RequireAdmin();

        app.MapPost("/api/albums/quality/grade-all", GradeAll)
            .WithName("GradeAllAlbumQuality")
            .WithSummary("Enqueue every linked album for reconciliation grading (skips unchanged).")
            .WithTags("Quality").RequireAdmin();

        app.MapPost("/api/albums/quality/grade-outdated", GradeOutdated)
            .WithName("GradeOutdatedAlbumQuality")
            .WithSummary("Enqueue only albums whose latest grade is outdated (prompt version or model changed since it was graded).")
            .WithTags("Quality").RequireAdmin();

        app.MapGet("/api/albums/quality/progress", GetProgress)
            .WithName("GetAlbumQualityProgress")
            .WithSummary("Current album grading run progress.")
            .WithTags("Quality").RequireAdmin();

        app.MapGet("/api/albums/quality/export", ExportAlbum)
            .WithName("ExportAlbumQuality")
            .WithSummary("Download the dossier + grade for one album (for feeding to an agent).")
            .WithTags("Quality").RequireAdmin();

        return app;
    }

    private record GradeRowDto(
        int CanonicalAlbumId, string? Artist, string? Album, int? Year,
        int Score, SongQualityVerdict Verdict, string? Summary, string? IssuesJson,
        int OwnedTrackCount, int CanonicalTrackCount, DateTime GradedAtUtc,
        int PromptVersion, string? Model);

    private static async Task<List<GradeRowDto>> LoadGradeRowsAsync(MusicHoarderDbContext db, CancellationToken ct) =>
        await db.CanonicalAlbumQualityGrades.LatestPerAlbum()
            .Join(db.CanonicalAlbums, g => g.CanonicalAlbumId, a => a.Id,
                (g, a) => new GradeRowDto(
                    a.Id, a.DisplayArtist, a.DisplayTitle, a.Year,
                    g.Score, g.Verdict, g.Summary, g.IssuesJson,
                    g.OwnedTrackCount, g.CanonicalTrackCount, g.GradedAtUtc,
                    g.PromptVersion, g.Model))
            .ToListAsync(ct);

    private static object ToAlbumRow(GradeRowDto r, string currentModel) => new
    {
        canonicalAlbumId = r.CanonicalAlbumId,
        artist = r.Artist,
        album = r.Album,
        year = r.Year,
        score = r.Score,
        verdict = r.Verdict.ToString(),
        summary = r.Summary,
        issues = GradingIssueJson.Parse(r.IssuesJson),
        ownedTrackCount = r.OwnedTrackCount,
        canonicalTrackCount = r.CanonicalTrackCount,
        gradedAtUtc = r.GradedAtUtc,
        isOutdated = GradeFreshness.IsAlbumGradeOutdated(r.PromptVersion, r.Model, currentModel),
    };

    internal static async Task<IResult> GetOverview(
        MusicHoarderDbContext db, IOptionsMonitor<QualityGradingOptions> options, CancellationToken ct)
    {
        var rows = await LoadGradeRowsAsync(db, ct);
        var currentModel = options.CurrentValue.Model;
        var fetchedTotal = await CountGradeableAsync(db, ct);
        var agg = QualityRollup.Aggregate(rows.Select(r => new QualityRollup.GradeRow(r.Verdict, r.Score, r.IssuesJson)));

        // Worst first, Ungradeable last (see VerdictSeverity) — never by the verdict's enum number.
        var worst = rows
            .OrderBy(r => VerdictSeverity.WorstFirstRank(r.Verdict))
            .ThenBy(r => r.Score)
            .ThenByDescending(r => r.GradedAtUtc)
            .Take(100)
            .Select(r => ToAlbumRow(r, currentModel))
            .ToList();

        var outdatedCount = rows.Count(r => GradeFreshness.IsAlbumGradeOutdated(r.PromptVersion, r.Model, currentModel));

        return Results.Ok(new
        {
            gradeableTotal = fetchedTotal,
            // Capped: an album graded before its tracks were deleted or re-matched keeps its grade
            // but is no longer one the caller owns tracks of.
            coverage = fetchedTotal == 0 ? 0d : Math.Min(1d, Math.Round((double)rows.Count / fetchedTotal, 3)),
            outdatedCount,
            library = new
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
            },
            wrongCount = agg.Verdicts.Wrong,
            worstOffenders = worst,
        });
    }

    /// <summary>
    /// How many fetched canonical albums the caller owns tracks of: the denominator of coverage.
    /// <para>
    /// <see cref="CanonicalAlbum"/> is catalog data with no per-user query filter, so it is counted
    /// only through the caller's own songs (which the query filter does scope), matched the way the
    /// album grader picks an album's owned tracks: Matched, not synthetic, and the normalized
    /// (album artist or artist, album) equal to the album's keys. That keeps the figure about the
    /// caller's library, and keeps the rest of the instance's catalog out of a non-admin's answer.
    /// </para>
    /// </summary>
    internal static async Task<int> CountGradeableAsync(MusicHoarderDbContext db, CancellationToken ct)
    {
        var owned = await db.Songs
            .AsNoTracking()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic
                && s.EnrichmentStatus == EnrichmentStatus.Matched
                && s.Album != null && s.Album != "")
            .Select(s => new { Artist = s.AlbumArtist ?? s.Artist, s.Album })
            .Distinct()
            .ToListAsync(ct);
        var keys = owned
            .Select(s => (Artist: TitleNormalizer.NormalizeForSearch(s.Artist), Album: TitleNormalizer.NormalizeForSearch(s.Album)))
            .ToHashSet();
        if (keys.Count == 0) return 0;

        var artistKeys = keys.Select(k => k.Artist).Distinct().ToList();
        var candidates = await db.CanonicalAlbums
            .AsNoTracking()
            .Where(a => a.Status == CanonicalAlbumStatus.Fetched && artistKeys.Contains(a.ArtistKey))
            .Select(a => new { a.ArtistKey, a.AlbumKey })
            .ToListAsync(ct);
        return candidates.Count(a => keys.Contains((a.ArtistKey, a.AlbumKey)));
    }

    private static async Task<IResult> GradeAlbum(
        string artist, string album, MusicHoarderDbContext db, IAlbumGradingService grader,
        IOptionsMonitor<QualityGradingOptions> options, IRuntimeSettingsService runtimeSettings, CancellationToken ct)
    {
        if (!options.CurrentValue.HasCredentials) return NotConfiguredProblem();
        if (!(await runtimeSettings.GetAsync(ct)).QualityGradingEnabled) return GradingDisabledProblem();

        var albumId = await ResolveAlbumIdAsync(artist, album, db, ct);
        if (albumId is null)
            return Results.NotFound(new { message = "Album is not linked to a provider album yet." });

        var result = await grader.GradeAlbumAsync(albumId.Value, force: true, ct);
        if (result.Outcome == GradeOutcome.NotConfigured) return NotConfiguredProblem();
        if (result.Outcome == GradeOutcome.Failed)
            return Results.Problem(title: "Grading failed", detail: result.Error, statusCode: 502,
                extensions: new Dictionary<string, object?> { ["errorCode"] = result.ErrorCode });

        var g = result.Grade;
        return Results.Ok(new
        {
            canonicalAlbumId = albumId,
            outcome = result.Outcome.ToString(),
            score = g?.Score,
            verdict = g?.Verdict.ToString(),
            summary = g?.Summary,
            issues = GradingIssueJson.Parse(g?.IssuesJson),
            gradedAtUtc = g?.GradedAtUtc,
        });
    }

    private static async Task<IResult> GradeAll(
        MusicHoarderDbContext db, AlbumGradingChannel channel,
        IOptionsMonitor<QualityGradingOptions> options, IRuntimeSettingsService runtimeSettings, CancellationToken ct)
    {
        if (!options.CurrentValue.HasCredentials) return NotConfiguredProblem();
        if (!(await runtimeSettings.GetAsync(ct)).QualityGradingEnabled) return GradingDisabledProblem();

        var ids = await db.CanonicalAlbums
            .WhereGradeable()
            .Select(a => a.Id)
            .ToListAsync(ct);

        channel.EnqueueRange(ids, force: false);
        return Results.Ok(new { enqueued = ids.Count });
    }

    private static async Task<IResult> GradeOutdated(
        MusicHoarderDbContext db, AlbumGradingChannel channel,
        IOptionsMonitor<QualityGradingOptions> options, IRuntimeSettingsService runtimeSettings, CancellationToken ct)
    {
        if (!options.CurrentValue.HasCredentials) return NotConfiguredProblem();
        if (!(await runtimeSettings.GetAsync(ct)).QualityGradingEnabled) return GradingDisabledProblem();

        var currentModel = options.CurrentValue.Model;

        // Albums whose latest grade is outdated (prompt version or model changed). force:false is fine —
        // the grader's own staleness check still re-grades on a version/model mismatch.
        var ids = await db.CanonicalAlbumQualityGrades.LatestPerAlbum()
            .WhereOutdated(currentModel)
            .Join(
                db.CanonicalAlbums.WhereGradeable(),
                g => g.CanonicalAlbumId, a => a.Id, (g, a) => a.Id)
            .ToListAsync(ct);

        channel.EnqueueRange(ids, force: false);
        return Results.Ok(new { enqueued = ids.Count });
    }

    private static async Task<IResult> GetProgress(
        AlbumGradingProgressTracker tracker, IOptionsMonitor<QualityGradingOptions> options,
        IRuntimeSettingsService runtimeSettings, CancellationToken ct)
    {
        var configured = options.CurrentValue.HasCredentials
            && (await runtimeSettings.GetAsync(ct)).QualityGradingEnabled;
        var err = tracker.GetLastError();
        object? lastError = err is not null ? new { code = err.Code, message = err.Message, atUtc = err.AtUtc } : null;

        var state = tracker.GetCurrent();
        if (state is null)
            return Results.Ok(new { active = false, aiGradingConfigured = configured, lastError });

        return Results.Ok(new
        {
            active = !state.IsComplete,
            aiGradingConfigured = configured,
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

    private static async Task<IResult> ExportAlbum(
        string artist, string album, MusicHoarderDbContext db, IAlbumGradingService grader, CancellationToken ct)
    {
        var albumId = await ResolveAlbumIdAsync(artist, album, db, ct);
        if (albumId is null)
            return Results.NotFound(new { message = "Album is not linked to a provider album yet." });

        var dossier = await grader.BuildDossierAsync(albumId.Value, ct);
        if (dossier is null)
            return Results.NotFound(new { message = "Album is not linked to a provider album yet." });

        var grade = await db.CanonicalAlbumQualityGrades
            .Where(g => g.CanonicalAlbumId == albumId)
            .OrderByDescending(g => g.GradedAtUtc)
            .FirstOrDefaultAsync(ct);

        return Results.Ok(new
        {
            generatedAtUtc = DateTime.UtcNow,
            dossier,
            grade = grade is null ? null : new
            {
                score = grade.Score,
                verdict = grade.Verdict.ToString(),
                summary = grade.Summary,
                issues = GradingIssueJson.Parse(grade.IssuesJson),
                model = grade.Model,
                promptVersion = grade.PromptVersion,
                gradedAtUtc = grade.GradedAtUtc,
            },
        });
    }

    /// <summary>Resolves a fetched canonical album id from the frontend's artist+album (normalized identity).</summary>
    private static async Task<int?> ResolveAlbumIdAsync(string artist, string album, MusicHoarderDbContext db, CancellationToken ct)
    {
        var artistKey = TitleNormalizer.NormalizeForSearch(artist);
        var albumKey = TitleNormalizer.NormalizeForSearch(album);
        if (artistKey.Length == 0 || albumKey.Length == 0)
            return null;

        return await db.CanonicalAlbums
            .Where(a => a.ArtistKey == artistKey && a.AlbumKey == albumKey && a.Status == CanonicalAlbumStatus.Fetched)
            .Select(a => (int?)a.Id)
            .FirstOrDefaultAsync(ct);
    }

    private static IResult NotConfiguredProblem() =>
        Results.Problem(title: "AI grading not configured",
            detail: "Set QualityGrading:ApiKey (and optionally BaseUrl/Model) to enable grading.",
            statusCode: StatusCodes.Status503ServiceUnavailable);

    private static IResult GradingDisabledProblem() =>
        Results.Problem(title: "AI grading disabled",
            detail: "AI quality grading is turned off in Settings. Enable it to grade albums.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
}
