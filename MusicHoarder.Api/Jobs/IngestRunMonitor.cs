using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Snapshots;

namespace MusicHoarder.Api.Jobs;

/// <summary>
/// Persists ingest sessions as <see cref="IngestRun"/> rows. The pipeline has no single "run"
/// concept — scan, fingerprint, enrich and build are independent steps — so a run is defined as
/// the window where <em>any</em> of those is running (a purge or download is not a run). This service watches <see cref="JobManager"/>
/// for the idle→running edge (open a run), refreshes its counters while active, and finalizes it
/// on the running→idle edge (status, duration, throughput). Rows are tagged with the owner's id
/// from <see cref="IOwnerLookupService"/> because hosted-service DB scopes have no current user.
/// </summary>
public class IngestRunMonitor(
    IServiceScopeFactory scopeFactory,
    JobManager jobManager,
    EnrichmentPipelineChannel enrichmentChannel,
    IOwnerLookupService ownerLookup,
    IOptions<MusicEnricherOptions> options,
    ILogger<IngestRunMonitor> logger) : BackgroundService
{
    private const int LogTailCap = 20;

    private static readonly JsonSerializerOptions LogJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JobType[] PipelineSteps =
        [JobType.Scan, JobType.Fingerprint, JobType.Enrich, JobType.Build];

    private Guid? _currentRunId;

    /// <summary>
    /// Pipeline counters as they stood when the current run opened. A run that finalizes with these
    /// same counters moved nothing and is discarded instead of persisted — otherwise the periodic
    /// source re-scan (see <c>AutoScanBackgroundService</c>) would write an empty run row every
    /// interval, forever, into a table that is never pruned.
    /// </summary>
    private PipelineCounts? _openCounts;

    private readonly HashSet<JobType> _observedRunning = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Ingest run monitor started.");

        await RecoverOrphanedRunsAsync(stoppingToken);

        var pollInterval = TimeSpan.FromSeconds(Math.Clamp(options.Value.IngestRunMonitorPollSeconds, 1, 60));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Ingest run monitor tick failed");
            }

            try
            {
                await Task.Delay(pollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// On boot, finalize any run left <see cref="IngestRunStatus.Running"/> by a previous process that
    /// died mid-ingest. <see cref="_currentRunId"/> and <see cref="JobManager"/> are both in-memory and
    /// reset to idle on every start, so a still-open run at startup can only be a crash orphan — never a
    /// legitimately active one. Without this the row stays "running" forever and the next run opens a new
    /// one, leaving a permanent phantom session in the run ledger. Guarded so a recovery failure (e.g.
    /// DB not ready) never blocks the monitor. Public for unit testing.
    /// </summary>
    public async Task RecoverOrphanedRunsAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

            // Load + SaveChanges rather than ExecuteUpdate: there are only ever a handful of orphans at
            // boot, and this works identically on the relational and in-memory (test) providers.
            var orphans = await db.IngestRuns
                .IgnoreQueryFilters()
                .Where(r => r.Status == IngestRunStatus.Running && r.EndedAtUtc == null)
                .ToListAsync(ct);

            if (orphans.Count > 0)
            {
                var now = DateTime.UtcNow;
                foreach (var run in orphans)
                {
                    run.Status = IngestRunStatus.Interrupted;
                    run.EndedAtUtc = now;
                }
                await db.SaveChangesAsync(ct);
                logger.LogWarning("Recovered {Count} orphaned ingest run(s) left Running by a previous process", orphans.Count);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to recover orphaned ingest runs on startup");
        }
    }

    /// <summary>
    /// One monitor iteration: detect running edges, refresh the open run's counters, and finalize
    /// on the idle edge. Public so the lifecycle can be unit-tested without the polling loop.
    /// </summary>
    public async Task TickAsync(CancellationToken ct)
    {
        // Track which steps participated in the current run so finalization ignores stale
        // Completed/Cancelled/Failed statuses left over from a previous run.
        var running = false;
        foreach (var step in PipelineSteps)
        {
            if (jobManager.GetRunStatus(step) != JobRunStatus.Running) continue;
            running = true;
            _observedRunning.Add(step);
        }

        if (running && _currentRunId is null)
        {
            await OpenRunAsync(ct);
        }
        else if (running && _currentRunId is { } openId)
        {
            await UpdateRunAsync(openId, finalize: false, ct);
        }
        else if (!running && _currentRunId is { } closeId)
        {
            await UpdateRunAsync(closeId, finalize: true, ct);
            _currentRunId = null;
            _openCounts = null;
            _observedRunning.Clear();
        }
    }

    private async Task OpenRunAsync(CancellationToken ct)
    {
        var opts = options.Value;
        var run = new IngestRun
        {
            Id = Guid.NewGuid(),
            OwnerUserId = ownerLookup.OwnerUserId,
            StartedAtUtc = DateTime.UtcNow,
            Status = IngestRunStatus.Running,
            SourcePath = opts.SourceDirectory ?? string.Empty,
            DestinationPath = opts.DestinationDirectory ?? string.Empty,
            TriggerLabel = enrichmentChannel.CurrentLabel,
        };

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        // Baseline for the did-anything-happen check at finalize. Same query the refresh tick already
        // runs every few seconds while a run is open, so the extra cost is noise. Counted before the row is
        // saved: a failure here must not leave a Running row nobody closes.
        var counts = await PipelineSnapshot.ComputeCountsAsync(ActiveSongs(db, run.OwnerUserId), ct);
        db.IngestRuns.Add(run);
        await db.SaveChangesAsync(ct);

        _openCounts = counts;
        _currentRunId = run.Id;
        logger.LogInformation("Opened ingest run {RunId}", run.Id);
    }

    private static IQueryable<SongMetadata> ActiveSongs(MusicHoarderDbContext db, Guid ownerId) =>
        db.Songs
            .IgnoreQueryFilters()
            .Where(s => s.DeletedAtUtc == null && s.OwnerUserId == ownerId);

    private async Task UpdateRunAsync(Guid runId, bool finalize, CancellationToken ct)
    {
        var ownerId = ownerLookup.OwnerUserId;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var run = await db.IngestRuns
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.Id == runId, ct);
        if (run is null) return;

        // The enrich cycle may start a tick after the run opened (e.g. a scan that later feeds
        // enrichment) — adopt its label once it appears so the run carries a meaningful trigger.
        if (run.TriggerLabel is null && enrichmentChannel.CurrentLabel is { } label)
            run.TriggerLabel = label;

        var active = ActiveSongs(db, ownerId);

        var counts = await PipelineSnapshot.ComputeCountsAsync(active, ct);

        // A run that ends clean with every counter exactly where it started moved nothing — the
        // periodic re-scan finding no new files is the common case. Drop the row rather than
        // accumulate an empty run every interval in a table nothing prunes. PipelineCounts is a
        // record, so this is plain value equality.
        //
        // Only ever discard a Completed run: a failed or cancelled one is worth keeping precisely
        // because it did nothing — that's the evidence an operator needs to see.
        if (finalize
            && _openCounts is { } openCounts
            && counts == openCounts
            && ResolveFinalStatus() == IngestRunStatus.Completed)
        {
            db.IngestRuns.Remove(run);
            await db.SaveChangesAsync(ct);
            logger.LogDebug("Discarded ingest run {RunId} — no pipeline counters changed", runId);
            return;
        }

        run.TracksDiscovered = counts.Discovered;
        run.TracksProcessed = counts.Processed;
        run.TracksFingerprinted = counts.Fingerprinted;
        run.TracksEnriched = counts.Enriched;
        run.TracksCopied = counts.Copied;
        run.TracksReview = counts.Review;
        run.TracksFailed = counts.Failed;

        if (_openCounts is { } opened)
        {
            run.NewTracks = counts.Discovered - opened.Discovered;
            run.NewlyBuilt = counts.Copied - opened.Copied;
            run.NewReview = counts.Review - opened.Review;
            run.NewFailed = counts.Failed - opened.Failed;
        }

        var now = DateTime.UtcNow;
        var activity = await PipelineSnapshot.ComputeRecentActivityAsync(active, LogTailCap, ct);
        run.LogTailJson = JsonSerializer.Serialize(
            activity.Select(a => RecentActivity.ToWire(a, now)),
            LogJsonOptions);

        if (finalize)
        {
            run.EndedAtUtc = now;
            run.Status = ResolveFinalStatus();
            var durationSeconds = (now - run.StartedAtUtc).TotalSeconds;
            run.ThroughputPerSec = durationSeconds > 0
                ? Math.Round(run.TracksProcessed / durationSeconds, 2)
                : 0;
        }

        await db.SaveChangesAsync(ct);

        if (finalize)
        {
            logger.LogInformation("Finalized ingest run {RunId} as {Status}", runId, run.Status);

            // Capture a pipeline-quality snapshot for the timeline. Reuses this finalize scope and is
            // guarded so a snapshot failure never breaks run finalization. CaptureAsync de-dups, so a
            // run that changed nothing measurable produces no new point.
            try
            {
                var snapshots = scope.ServiceProvider.GetRequiredService<IEnrichmentSnapshotService>();
                await snapshots.CaptureAsync(ownerId, SnapshotTrigger.PipelineRun, run.TriggerLabel, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to capture pipeline snapshot for run {RunId}", runId);
            }
        }
    }

    private IngestRunStatus ResolveFinalStatus()
    {
        var anyFailed = false;
        var anyCancelled = false;
        foreach (var step in _observedRunning)
        {
            switch (jobManager.GetRunStatus(step))
            {
                case JobRunStatus.Failed:
                    anyFailed = true;
                    break;
                case JobRunStatus.Cancelled:
                    anyCancelled = true;
                    break;
            }
        }

        if (anyFailed) return IngestRunStatus.Failed;
        if (anyCancelled) return IngestRunStatus.Cancelled;
        return IngestRunStatus.Completed;
    }
}
