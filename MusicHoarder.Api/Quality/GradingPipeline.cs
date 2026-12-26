using System.Diagnostics;
using System.Text.Json;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Quality;

/// <summary>
/// Shared execution pipeline for <see cref="AlbumGradingService"/> and
/// <see cref="QualityGradingService"/>: fingerprints the dossier, checks idempotency against the
/// latest grade, verifies client availability, runs a timed LLM grade request with error handling,
/// and persists the grade row.
/// </summary>
internal static class GradingPipeline
{
    private static readonly JsonSerializerOptions CompactJson = new(JsonSerializerDefaults.Web);

    internal readonly record struct ExistingGradeInfo(
        bool IsBlank,
        string? InputFingerprint,
        string? Model,
        int PromptVersion);

    internal readonly record struct GradedValues(
        GradingResult Parsed,
        string? IssuesJson,
        string InputFingerprint,
        int DurationMs,
        string RawResponseJson,
        DateTime GradedAtUtc);

    internal static async Task<TResult> ExecuteAsync<TDossier, TGrade, TResult>(
        MusicHoarderDbContext db,
        IChatCompletionClient chatClient,
        QualityGradingOptions opts,
        ILogger logger,
        string subject,
        int promptVersion,
        TDossier dossier,
        bool force,
        Func<CancellationToken, Task<TGrade?>> loadLatestAsync,
        Func<TGrade, ExistingGradeInfo> inspectLatest,
        Func<IReadOnlyList<ChatMessage>> buildMessages,
        Func<GradedValues, TGrade> createGrade,
        Func<GradeOutcome, TGrade?, string?, string?, TResult> createResult,
        CancellationToken ct)
        where TGrade : class
    {
        var fingerprint = DossierFingerprint.Of(dossier);
        var latest = await loadLatestAsync(ct);

        // A blank grade (an empty reply stored as "ungradeable") is never reused: it judged nothing.
        if (!force && latest is not null)
        {
            var info = inspectLatest(latest);
            if (!info.IsBlank
                && info.InputFingerprint == fingerprint
                && info.Model == opts.Model
                && info.PromptVersion == promptVersion)
            {
                return createResult(GradeOutcome.Skipped, latest, null, null);
            }
        }

        if (!await chatClient.IsAvailableForAsync(opts, ct))
            return createResult(GradeOutcome.NotConfigured, latest, null, null);

        GradingResult parsed;
        string rawContent;
        var sw = Stopwatch.StartNew();
        try
        {
            (parsed, rawContent) = await GradingCompletion.RequestGradeAsync(
                chatClient, buildMessages(), opts, logger, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Quality grading failed for {Subject}", subject);
            return createResult(GradeOutcome.Failed, latest, ex.Message, GradingErrorCode.Of(ex));
        }
        sw.Stop();

        var durationMs = (int)Math.Min(int.MaxValue, sw.ElapsedMilliseconds);
        var issuesJson = parsed.Issues.Count > 0 ? JsonSerializer.Serialize(parsed.Issues, CompactJson) : null;
        var storedRaw = rawContent.Length > BlankGrade.MaxStoredResponseChars
            ? rawContent[..BlankGrade.MaxStoredResponseChars]
            : rawContent;

        var grade = createGrade(new GradedValues(
            parsed, issuesJson, fingerprint, durationMs, storedRaw, DateTime.UtcNow));

        db.Set<TGrade>().Add(grade);
        await db.SaveChangesAsync(ct);

        return createResult(GradeOutcome.Graded, grade, null, null);
    }
}
