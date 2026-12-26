using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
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
    : GradingBackgroundServiceBase<GradeAlbumWorkItem>(
        scopeFactory, channel, progressTracker, runtimeSettings, options, logger)
{
    protected override string ServiceLabel => "Album";
    protected override string EntityLabel => "album";

    // Give the canonical-album fetch sweep a head start so there are albums to grade.
    protected override TimeSpan InitialSweepDelay => TimeSpan.FromSeconds(20);

    protected override bool IsAutoGradeEnabled(QualityGradingOptions opts) => opts.AutoGradeAlbums;

    protected override int GetItemId(GradeAlbumWorkItem item) => item.CanonicalAlbumId;

    protected override async Task<GradeItemOutcome> GradeItemAsync(GradeAlbumWorkItem item, CancellationToken ct)
    {
        var result = await gradingService.GradeAlbumAsync(item.CanonicalAlbumId, item.Force, ct);
        return new GradeItemOutcome(result.Outcome, result.Error, result.ErrorCode);
    }

    private static IQueryable<CanonicalAlbum> GradeableAlbums(MusicHoarderDbContext db) =>
        db.CanonicalAlbums
            .AsNoTracking()
            .WhereGradeable();

    protected override Task<List<SweepCandidate>> FetchRecentCandidatesAsync(
        MusicHoarderDbContext db, int batchSize, CancellationToken ct) =>
        GradeableAlbums(db)
            .Where(a => !db.CanonicalAlbumQualityGrades.IgnoreQueryFilters().Any(g => g.CanonicalAlbumId == a.Id
                && (a.FetchedAtUtc == null || g.GradedAtUtc >= a.FetchedAtUtc)))
            .OrderByDescending(a => a.FetchedAtUtc)
            .Take(batchSize)
            .Select(a => new SweepCandidate(a.Id, a.FetchedAtUtc))
            .ToListAsync(ct);

    protected override Task<List<SweepCandidate>> FetchBlankGradeCandidatesAsync(
        MusicHoarderDbContext db, int afterId, int batchSize, CancellationToken ct)
    {
        var maybeBlank = db.CanonicalAlbumQualityGrades.IgnoreQueryFilters().LatestPerAlbum().WhereMaybeBlank();
        return GradeableAlbums(db)
            .Where(a => a.Id > afterId && maybeBlank.Any(g => g.CanonicalAlbumId == a.Id))
            .OrderBy(a => a.Id)
            .Take(batchSize)
            .Select(a => new SweepCandidate(a.Id, a.FetchedAtUtc))
            .ToListAsync(ct);
    }

    protected override async Task<Dictionary<int, LatestGradeSummary>> LoadLatestGradeSummariesAsync(
        MusicHoarderDbContext db, List<int> candidateIds, CancellationToken ct)
    {
        var latestByAlbum = await db.CanonicalAlbumQualityGrades
            .IgnoreQueryFilters()
            .Where(g => candidateIds.Contains(g.CanonicalAlbumId))
            .GroupBy(g => g.CanonicalAlbumId)
            .Select(grp => grp.OrderByDescending(g => g.GradedAtUtc).First())
            .ToListAsync(ct);
        return latestByAlbum.ToDictionary(
            g => g.CanonicalAlbumId,
            g => new LatestGradeSummary(g.GradedAtUtc, g.IsBlank()));
    }
}
