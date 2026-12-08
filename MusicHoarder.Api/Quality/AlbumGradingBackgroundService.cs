using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Settings;

namespace MusicHoarder.Api.Quality;

/// <summary>
/// Consumes <see cref="AlbumGradingChannel"/> with bounded concurrency + a request-rate gate shared by
/// its workers, and (when enabled) periodically sweeps for reconciled-but-ungraded/stale albums and
/// enqueues them. Mirrors <see cref="QualityGradingBackgroundService"/> and reads the same LLM
/// settings, but holds its own rate gate, so the two graders' budgets add up rather than share.
/// </summary>
public class AlbumGradingBackgroundService(
    IServiceScopeFactory scopeFactory,
    AlbumGradingChannel channel,
    AlbumGradingProgressTracker progressTracker,
    IAlbumGradingService gradingService,
    IRuntimeSettingsService runtimeSettings,
    IOptionsMonitor<QualityGradingOptions> options,
    ILogger<AlbumGradingBackgroundService> logger)
    : GradingBackgroundServiceBase<GradeAlbumWorkItem>(channel, progressTracker, options, logger)
{
    // Last album id of the previous sweep's page of possibly-blank grades; 0 starts from the top.
    private int _blankGradeCursor;

    protected override string ServiceLabel => "Album";
    protected override string EntityLabel => "album";

    protected override bool IsAutoGradeEnabled(QualityGradingOptions opts) => opts.AutoGradeAlbums;

    protected override int GetItemId(GradeAlbumWorkItem item) => item.CanonicalAlbumId;

    protected override async Task<GradeItemOutcome> GradeItemAsync(GradeAlbumWorkItem item, CancellationToken ct)
    {
        var result = await gradingService.GradeAlbumAsync(item.CanonicalAlbumId, item.Force, ct);
        return new GradeItemOutcome(result.Outcome, result.Error, result.ErrorCode);
    }

    protected override Task RunAutoSweepLoopAsync(CancellationToken ct) =>
        IdleBackoffSweepLoop.RunAsync(
            // Give the canonical-album fetch sweep a head start so there are albums to grade.
            initialDelay: TimeSpan.FromSeconds(20),
            baseIdleSeconds: () => Options.CurrentValue.IdleDelaySeconds,
            maxIdleSeconds: 300,
            sweep: async token =>
            {
                var opts = Options.CurrentValue;
                var enabled = (await runtimeSettings.GetAsync(token).ConfigureAwait(false)).QualityGradingEnabled;
                return enabled && opts.HasCredentials && opts.AutoGradeAlbums
                    && await EnqueueUngradedAsync(opts, token) > 0;
            },
            onSweepFailed: ex => Logger.LogWarning(ex, "Album auto-grade sweep failed"),
            ct);

    /// <summary>Finds fetched albums whose latest grade is missing, stale or blank and enqueues them. Returns the count enqueued.</summary>
    internal async Task<int> EnqueueUngradedAsync(QualityGradingOptions opts, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var fetched = db.CanonicalAlbums
            .AsNoTracking()
            .WhereGradeable();

        var candidates = await fetched
            .OrderByDescending(a => a.FetchedAtUtc)
            .Take(opts.BatchSize)
            .Select(a => new { a.Id, a.FetchedAtUtc })
            .ToListAsync(ct);

        // Blank grades (see BlankGrade) found by their latest grade, a page per sweep walked in id
        // order — they mostly sit outside the newest window above. Mirrors the song sweep.
        var maybeBlank = db.CanonicalAlbumQualityGrades.IgnoreQueryFilters().LatestPerAlbum().WhereMaybeBlank();
        var cursor = _blankGradeCursor;
        var blankPage = await fetched
            .Where(a => a.Id > cursor && maybeBlank.Any(g => g.CanonicalAlbumId == a.Id))
            .OrderBy(a => a.Id)
            .Take(opts.BatchSize)
            .Select(a => new { a.Id, a.FetchedAtUtc })
            .ToListAsync(ct);
        _blankGradeCursor = blankPage.Count < opts.BatchSize ? 0 : blankPage[^1].Id;

        candidates = candidates.Concat(blankPage).DistinctBy(c => c.Id).ToList();
        if (candidates.Count == 0) return 0;

        var ids = candidates.Select(c => c.Id).ToList();
        var latestByAlbum = await db.CanonicalAlbumQualityGrades
            .IgnoreQueryFilters()
            .Where(g => ids.Contains(g.CanonicalAlbumId))
            .GroupBy(g => g.CanonicalAlbumId)
            .Select(grp => grp.OrderByDescending(g => g.GradedAtUtc).First())
            .ToListAsync(ct);
        var latest = latestByAlbum.ToDictionary(g => g.CanonicalAlbumId);

        // Drop albums still inside their post-failure backoff, and prune entries that have expired.
        var now = DateTime.UtcNow;
        FailureBackoff.Prune(now);

        var needsGrading = candidates.Where(c =>
        {
            if (FailureBackoff.IsBackingOff(c.Id, now)) return false;
            // A prompt-version or model change is NOT auto-regraded here (it would re-grade every
            // album on a config bump); such grades are surfaced as "outdated" and regraded only on an
            // explicit manual / "regrade outdated" action. See AlbumQualityEndpoints grade-outdated.
            latest.TryGetValue(c.Id, out var g);
            return GradeFreshness.NeedsGrading(g?.GradedAtUtc, c.FetchedAtUtc, g?.IsBlank() == true);
        }).Select(c => c.Id).ToList();

        if (needsGrading.Count > 0)
        {
            Channel.EnqueueRange(needsGrading, force: false);
            Logger.LogInformation("Auto-grade sweep enqueued {Count} albums", needsGrading.Count);
        }

        return needsGrading.Count;
    }
}
