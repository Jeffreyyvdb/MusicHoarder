using Microsoft.Extensions.Options;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.RateLimiting;
using MusicHoarder.Api.Settings;

namespace MusicHoarder.Api.Quality;

/// <summary>
/// Shared background worker orchestration for quality grading pipelines
/// (<see cref="QualityGradingBackgroundService"/>, <see cref="AlbumGradingBackgroundService"/>).
/// Each concrete service instance owns its own <see cref="RequestRateGate"/>,
/// <see cref="FailureBackoffTracker"/>, and blank-grade sweep cursor so song and album rate
/// budgets, backoff windows, and sweep pagination stay independent.
/// </summary>
public abstract class GradingBackgroundServiceBase<TItem>(
    IServiceScopeFactory scopeFactory,
    GradingChannelBase<TItem> channel,
    QualityGradingProgressTracker progressTracker,
    IRuntimeSettingsService runtimeSettings,
    IOptionsMonitor<QualityGradingOptions> options,
    ILogger logger,
    BackgroundWorkStatus? status = null,
    string? statusJobId = null) : BackgroundService
{
    private readonly RequestRateGate _rateGate = new();
    private int _warnedNotConfigured;
    // Last entity id of the previous sweep's page of possibly-blank grades; 0 starts from the top.
    private int _blankGradeCursor;

    protected IServiceScopeFactory ScopeFactory { get; } = scopeFactory;
    protected GradingChannelBase<TItem> Channel { get; } = channel;
    protected IOptionsMonitor<QualityGradingOptions> Options { get; } = options;
    protected ILogger Logger { get; } = logger;

    /// <summary>
    /// Entities that just failed to grade. A failure persists no grade row, so without this backoff
    /// the auto-sweep re-enqueues them every sweep.
    /// </summary>
    protected FailureBackoffTracker FailureBackoff { get; } = new();

    protected readonly record struct GradeItemOutcome(
        GradeOutcome Outcome,
        string? Error = null,
        string? ErrorCode = null);

    protected readonly record struct SweepCandidate(int Id, DateTime? UpdatedAtUtc);

    protected readonly record struct LatestGradeSummary(DateTime GradedAtUtc, bool IsBlank);

    protected abstract string ServiceLabel { get; }
    protected abstract string EntityLabel { get; }
    protected abstract TimeSpan InitialSweepDelay { get; }

    protected abstract bool IsAutoGradeEnabled(QualityGradingOptions opts);
    protected abstract int GetItemId(TItem item);
    protected abstract Task<GradeItemOutcome> GradeItemAsync(TItem item, CancellationToken ct);
    protected abstract Task<List<SweepCandidate>> FetchRecentCandidatesAsync(
        MusicHoarderDbContext db, int batchSize, CancellationToken ct);
    protected abstract Task<List<SweepCandidate>> FetchBlankGradeCandidatesAsync(
        MusicHoarderDbContext db, int afterId, int batchSize, CancellationToken ct);
    protected abstract Task<Dictionary<int, LatestGradeSummary>> LoadLatestGradeSummariesAsync(
        MusicHoarderDbContext db, List<int> candidateIds, CancellationToken ct);

    /// <summary>
    /// Invoked on the worker call that drains the last in-flight item (the run→idle edge).
    /// </summary>
    protected virtual Task OnRunCompletedAsync(CancellationToken ct) => Task.CompletedTask;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opts = Options.CurrentValue;
        Logger.LogInformation(
            "{ServiceLabel} grading service started. Configured={Configured} Auto={Auto} Concurrency={Concurrency}",
            ServiceLabel, opts.IsConfigured, IsAutoGradeEnabled(opts), opts.Concurrency);

        var workers = Enumerable.Range(0, Math.Max(1, opts.Concurrency))
            .Select(i => RunWorkerAsync(i, stoppingToken))
            .ToArray();

        var sweep = RunAutoSweepLoopAsync(stoppingToken);

        await Task.WhenAll([sweep, .. workers]);
    }

    private Task RunAutoSweepLoopAsync(CancellationToken ct)
    {
        // Whether the last sweep found work; null when it did not look, or failed.
        bool? swept = null;
        return IdleBackoffSweepLoop.RunAsync(
            initialDelay: InitialSweepDelay,
            baseIdleSeconds: () => Options.CurrentValue.IdleDelaySeconds,
            maxIdleSeconds: 300,
            sweep: async token =>
            {
                swept = null;
                var opts = Options.CurrentValue;
                var enabled = (await runtimeSettings.GetAsync(token).ConfigureAwait(false)).QualityGradingEnabled;
                if (!(enabled && opts.HasCredentials && IsAutoGradeEnabled(opts)))
                    return false;

                if (statusJobId is not null)
                    status?.Working(statusJobId);

                var enqueued = await EnqueueUngradedAsync(opts, token);

                swept = enqueued > 0;
                return enqueued > 0;
            },
            onSweepFailed: ex =>
            {
                Logger.LogWarning(ex, "{ServiceLabel} auto-grade sweep failed", ServiceLabel);
                if (statusJobId is not null)
                    status?.Failing(statusJobId, ex, null);
            },
            ct,
            onWaiting: wait =>
            {
                if (statusJobId is not null && swept is { } worked)
                    status?.Idle(statusJobId, DateTime.UtcNow + wait, worked);
            });
    }

    /// <summary>Finds gradeable entities whose latest grade is missing, stale or blank and enqueues them. Returns the count enqueued.</summary>
    internal async Task<int> EnqueueUngradedAsync(QualityGradingOptions opts, CancellationToken ct)
    {
        using var scope = ScopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var candidates = await FetchRecentCandidatesAsync(db, opts.BatchSize, ct);

        // Blank grades (see BlankGrade) mostly sit outside the newest window above, so they are
        // found by their latest grade instead: a page per sweep, walked in id order so rows that
        // stay blank (backing off, or re-read as a real "ungradeable") can't hold every later one
        // out of the page.
        var blankPage = await FetchBlankGradeCandidatesAsync(db, _blankGradeCursor, opts.BatchSize, ct);
        _blankGradeCursor = blankPage.Count < opts.BatchSize ? 0 : blankPage[^1].Id;

        candidates = candidates.Concat(blankPage).DistinctBy(c => c.Id).ToList();
        if (candidates.Count == 0) return 0;

        var ids = candidates.Select(c => c.Id).ToList();
        var latest = await LoadLatestGradeSummariesAsync(db, ids, ct);

        // Drop entities still inside their post-failure backoff, and prune entries that have expired.
        var now = DateTime.UtcNow;
        FailureBackoff.Prune(now);

        var needsGrading = candidates.Where(c =>
        {
            if (FailureBackoff.IsBackingOff(c.Id, now)) return false;
            // A prompt-version or model change is NOT auto-regraded here: it would re-grade the whole
            // library on every config bump. Such grades are surfaced as "outdated" in the API and
            // regraded only on an explicit manual / "regrade outdated" action.
            var hasGrade = latest.TryGetValue(c.Id, out var g);
            return GradeFreshness.NeedsGrading(
                hasGrade ? g.GradedAtUtc : null,
                c.UpdatedAtUtc,
                hasGrade && g.IsBlank);
        }).Select(c => c.Id).ToList();

        if (needsGrading.Count > 0)
        {
            Channel.EnqueueRange(needsGrading, force: false);
            Logger.LogInformation("Auto-grade sweep enqueued {Count} {EntityLabel}s", needsGrading.Count, EntityLabel);
        }

        return needsGrading.Count;
    }

    private async Task RunWorkerAsync(int workerId, CancellationToken ct)
    {
        await foreach (var item in Channel.Reader.ReadAllAsync(ct))
        {
            var itemId = GetItemId(item);
            var runCompleted = false;
            try
            {
                if (ct.IsCancellationRequested) break;

                await _rateGate.WaitAsync(Options.CurrentValue.RequestsPerSecond, ct);
                var result = await GradeItemAsync(item, ct);

                switch (result.Outcome)
                {
                    case GradeOutcome.Graded:
                        Interlocked.Exchange(ref _warnedNotConfigured, 0);
                        FailureBackoff.Clear(itemId); // recovered — clear any backoff
                        progressTracker.IncrementGraded();
                        break;
                    case GradeOutcome.NotConfigured:
                        // Throttle: warn once per "not configured" streak so logs explain the no-op
                        // (the queue can hold hundreds of items) without flooding.
                        if (Interlocked.Exchange(ref _warnedNotConfigured, 1) == 0)
                            Logger.LogWarning(
                                "{ServiceLabel} grading is enqueued but not configured — skipping. Set QualityGrading:ApiKey (env QualityGrading__ApiKey) to enable grading.",
                                ServiceLabel);
                        progressTracker.IncrementSkipped();
                        break;
                    case GradeOutcome.Skipped:
                    case GradeOutcome.NotFound:
                        progressTracker.IncrementSkipped();
                        break;
                    default:
                        BackOff(itemId);
                        progressTracker.RecordError(result.ErrorCode ?? "error", result.Error);
                        progressTracker.IncrementFailed();
                        break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                BackOff(itemId);
                Logger.LogWarning(
                    ex,
                    "{ServiceLabel} grading worker {WorkerId} failed on {EntityLabel} {EntityId}",
                    ServiceLabel, workerId, EntityLabel, itemId);
                progressTracker.RecordError("error", ex.Message);
                progressTracker.IncrementFailed();
            }
            finally
            {
                runCompleted = Channel.MarkProcessed(itemId);
            }

            if (runCompleted)
                await OnRunCompletedAsync(ct);
        }
    }

    /// <summary>Marks an entity as recently-failed so the auto-sweep skips it for the backoff window.</summary>
    protected void BackOff(int itemId) =>
        FailureBackoff.MarkFailed(itemId, TimeSpan.FromSeconds(Options.CurrentValue.FailureBackoffSeconds));
}
