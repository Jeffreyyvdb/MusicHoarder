using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Quality;
using MusicHoarder.Api.Settings;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// Helpers shared by <see cref="QualityEndpoints"/> and <see cref="AlbumQualityEndpoints"/> so
/// error responses, rollup DTOs, and progress payloads stay consistent across song and album grading.
/// </summary>
internal static class QualityEndpointHelpers
{
    public static IResult NotConfiguredProblem() =>
        Results.Problem(
            title: "AI grading not configured",
            detail: "Set QualityGrading:ApiKey (and optionally BaseUrl/Model) to enable grading.",
            statusCode: StatusCodes.Status503ServiceUnavailable);

    public static IResult GradingDisabledProblem(string target) =>
        Results.Problem(
            title: "AI grading disabled",
            detail: $"AI quality grading is turned off in Settings. Enable it to grade {target}.",
            statusCode: StatusCodes.Status503ServiceUnavailable);

    public static object AggregateToDto(QualityAggregate agg) => new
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

    public static async Task<IResult> GetProgressAsync(
        QualityGradingProgressTracker tracker,
        IOptionsMonitor<QualityGradingOptions> options,
        IRuntimeSettingsService runtimeSettings,
        CancellationToken ct)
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
}
