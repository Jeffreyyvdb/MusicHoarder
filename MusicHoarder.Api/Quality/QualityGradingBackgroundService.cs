using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.Jobs;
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
    : GradingBackgroundServiceBase<GradeWorkItem>(channel, progressTracker, options, logger)
{
    // Last song id of the previous sweep's page of possibly-blank grades; 0 starts from the top.
    private int _blankGradeCursor;

    protected override string ServiceLabel => "Quality";
    protected override string EntityLabel => "song";

    protected override bool IsAutoGradeEnabled(QualityGradingOptions opts) => opts.AutoGradeAfterEnrichment;

    protected override int GetItemId(GradeWorkItem item) => item.SongId;

    protected override async Task<GradeItemOutcome> GradeItemAsync(GradeWorkItem item, CancellationToken ct)
    {
        var result = await gradingService.GradeSongAsync(item.SongId, item.Force, ct);
        return new GradeItemOutcome(result.Outcome, result.Error, result.ErrorCode);
    }

    protected override Task RunAutoSweepLoopAsync(CancellationToken ct) =>
        IdleBackoffSweepLoop.RunAsync(
            // Small initial delay so the enrichment backfill has a head start before we sweep.
            initialDelay: TimeSpan.FromSeconds(10),
            baseIdleSeconds: () => Options.CurrentValue.IdleDelaySeconds,
            maxIdleSeconds: 300,
            sweep: async token =>
            {
                var opts = Options.CurrentValue;
                var enabled = (await runtimeSettings.GetAsync(token).ConfigureAwait(false)).QualityGradingEnabled;
                if (!(enabled && opts.HasCredentials && opts.AutoGradeAfterEnrichment))
                    return false;

                status?.Working(BackgroundJobIds.QualityGrading);
                var enqueued = await EnqueueUngradedAsync(opts, token);
                status?.Idle(
                    BackgroundJobIds.QualityGrading,
                    DateTime.UtcNow.AddSeconds(Math.Max(1, opts.IdleDelaySeconds)),
                    worked: enqueued > 0);
                return enqueued > 0;
            },
            onSweepFailed: ex =>
            {
                Logger.LogWarning(ex, "Quality auto-grade sweep failed");
                status?.Failing(BackgroundJobIds.QualityGrading, ex, null);
            },
            ct);

    /// <summary>Finds gradeable songs whose latest grade is missing, stale or blank and enqueues them. Returns the count enqueued.</summary>
    internal async Task<int> EnqueueUngradedAsync(QualityGradingOptions opts, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var gradeable = db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .WhereGradeable();

        var candidates = await gradeable
            .OrderByDescending(s => s.EnrichedAtUtc)
            .Take(opts.BatchSize)
            .Select(s => new { s.Id, s.EnrichedAtUtc })
            .ToListAsync(ct);

        // Blank grades (see BlankGrade) mostly sit on songs enriched long ago, outside the newest
        // window above, so they are found by their latest grade instead: a page per sweep, walked
        // in id order so rows that stay blank (backing off, or re-read as a real "ungradeable")
        // can't hold every later one out of the page.
        var maybeBlank = db.SongQualityGrades.IgnoreQueryFilters().LatestPerSong().WhereMaybeBlank();
        var cursor = _blankGradeCursor;
        var blankPage = await gradeable
            .Where(s => s.Id > cursor && maybeBlank.Any(g => g.SongId == s.Id))
            .OrderBy(s => s.Id)
            .Take(opts.BatchSize)
            .Select(s => new { s.Id, s.EnrichedAtUtc })
            .ToListAsync(ct);
        _blankGradeCursor = blankPage.Count < opts.BatchSize ? 0 : blankPage[^1].Id;

        candidates = candidates.Concat(blankPage).DistinctBy(c => c.Id).ToList();
        if (candidates.Count == 0) return 0;

        var ids = candidates.Select(c => c.Id).ToList();

        // Latest grade per candidate song, in one query.
        var latestByGrade = await db.SongQualityGrades
            .IgnoreQueryFilters()
            .Where(g => ids.Contains(g.SongId))
            .GroupBy(g => g.SongId)
            .Select(grp => grp.OrderByDescending(g => g.GradedAtUtc).First())
            .ToListAsync(ct);

        var latest = latestByGrade.ToDictionary(g => g.SongId);

        // Drop songs still inside their post-failure backoff, and prune entries that have expired.
        var now = DateTime.UtcNow;
        FailureBackoff.Prune(now);

        var needsGrading = candidates.Where(c =>
        {
            if (FailureBackoff.IsBackingOff(c.Id, now)) return false;
            // A prompt-version or model change is NOT auto-regraded here: it would re-grade the whole
            // library on every config bump. Such grades are surfaced as "outdated" in the API and
            // regraded only on an explicit manual / "regrade outdated" action (force:false still lets
            // the grader itself detect the version/model mismatch). See QualityEndpoints grade-outdated.
            latest.TryGetValue(c.Id, out var g);
            return GradeFreshness.NeedsGrading(g?.GradedAtUtc, c.EnrichedAtUtc, g?.IsBlank() == true);
        }).Select(c => c.Id).ToList();

        if (needsGrading.Count > 0)
        {
            Channel.EnqueueRange(needsGrading, force: false);
            Logger.LogInformation("Auto-grade sweep enqueued {Count} songs", needsGrading.Count);
        }

        return needsGrading.Count;
    }

    // The call that drained the last in-flight item closes the grading run — capture a
    // timeline snapshot so fresh AI scores land on the performance timeline.
    protected override Task OnRunCompletedAsync(CancellationToken ct) => CaptureGradingSnapshotAsync(ct);

    private async Task CaptureGradingSnapshotAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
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
