using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Settings;
using MusicHoarder.Api.Snapshots;

namespace MusicHoarder.Api.Quality;

/// <summary>
/// Consumes <see cref="QualityGradingChannel"/> with bounded concurrency + a shared request-rate
/// gate, and (when enabled) periodically sweeps for enriched-but-ungraded/stale songs and enqueues
/// them — the "automatic grading stage". Manual grading enqueues here too, so both paths share the
/// same workers and rate limit.
/// </summary>
public class QualityGradingBackgroundService(
    IServiceScopeFactory scopeFactory,
    QualityGradingChannel channel,
    QualityGradingProgressTracker progressTracker,
    IQualityGradingService gradingService,
    IRuntimeSettingsService runtimeSettings,
    IOwnerLookupService ownerLookup,
    IOptionsMonitor<QualityGradingOptions> options,
    ILogger<QualityGradingBackgroundService> logger,
    BackgroundWorkStatus? status = null)
    : GradingBackgroundServiceBase<GradeWorkItem>(
        scopeFactory, channel, progressTracker, runtimeSettings, options, logger, status, BackgroundJobIds.QualityGrading)
{
    protected override string ServiceLabel => "Quality";
    protected override string EntityLabel => "song";

    // Small initial delay so the enrichment backfill has a head start before we sweep.
    protected override TimeSpan InitialSweepDelay => TimeSpan.FromSeconds(10);

    protected override bool IsAutoGradeEnabled(QualityGradingOptions opts) => opts.AutoGradeAfterEnrichment;

    protected override int GetItemId(GradeWorkItem item) => item.SongId;

    protected override async Task<GradeItemOutcome> GradeItemAsync(GradeWorkItem item, CancellationToken ct)
    {
        var result = await gradingService.GradeSongAsync(item.SongId, item.Force, ct);
        return new GradeItemOutcome(result.Outcome, result.Error, result.ErrorCode);
    }

    private static IQueryable<SongMetadata> GradeableSongs(MusicHoarderDbContext db) =>
        db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .WhereGradeable();

    protected override Task<List<SweepCandidate>> FetchRecentCandidatesAsync(
        MusicHoarderDbContext db, int batchSize, CancellationToken ct) =>
        GradeableSongs(db)
            // In the query, so a page of graded songs cannot hide the ungraded ones behind it.
            .Where(s => !db.SongQualityGrades.IgnoreQueryFilters().Any(g => g.SongId == s.Id
                && (s.EnrichedAtUtc == null || g.GradedAtUtc >= s.EnrichedAtUtc)))
            .OrderByDescending(s => s.EnrichedAtUtc)
            .Take(batchSize)
            .Select(s => new SweepCandidate(s.Id, s.EnrichedAtUtc))
            .ToListAsync(ct);

    protected override Task<List<SweepCandidate>> FetchBlankGradeCandidatesAsync(
        MusicHoarderDbContext db, int afterId, int batchSize, CancellationToken ct)
    {
        var maybeBlank = db.SongQualityGrades.IgnoreQueryFilters().LatestPerSong().WhereMaybeBlank();
        return GradeableSongs(db)
            .Where(s => s.Id > afterId && maybeBlank.Any(g => g.SongId == s.Id))
            .OrderBy(s => s.Id)
            .Take(batchSize)
            .Select(s => new SweepCandidate(s.Id, s.EnrichedAtUtc))
            .ToListAsync(ct);
    }

    protected override async Task<Dictionary<int, LatestGradeSummary>> LoadLatestGradeSummariesAsync(
        MusicHoarderDbContext db, List<int> candidateIds, CancellationToken ct)
    {
        // Latest grade per candidate song, in one query.
        var latestByGrade = await db.SongQualityGrades
            .IgnoreQueryFilters()
            .Where(g => candidateIds.Contains(g.SongId))
            .GroupBy(g => g.SongId)
            .Select(grp => grp.OrderByDescending(g => g.GradedAtUtc).First())
            .ToListAsync(ct);

        return latestByGrade.ToDictionary(
            g => g.SongId,
            g => new LatestGradeSummary(g.GradedAtUtc, g.IsBlank()));
    }

    // The call that drained the last in-flight item closes the grading run — capture a
    // timeline snapshot so fresh AI scores land on the performance timeline.
    protected override Task OnRunCompletedAsync(CancellationToken ct) => CaptureGradingSnapshotAsync(ct);

    private async Task CaptureGradingSnapshotAsync(CancellationToken ct)
    {
        try
        {
            using var scope = ScopeFactory.CreateScope();
            var snapshots = scope.ServiceProvider.GetRequiredService<IEnrichmentSnapshotService>();
            await snapshots.CaptureAsync(ownerLookup.OwnerUserId, SnapshotTrigger.GradingRun, "ai grading", ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // shutting down — skip
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to capture grading snapshot");
        }
    }
}
