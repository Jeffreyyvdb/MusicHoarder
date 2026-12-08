using Microsoft.Extensions.Options;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.RateLimiting;

namespace MusicHoarder.Api.Quality;

/// <summary>
/// Shared background worker orchestration for quality grading pipelines
/// (<see cref="QualityGradingBackgroundService"/>, <see cref="AlbumGradingBackgroundService"/>).
/// Each concrete service instance owns its own <see cref="RequestRateGate"/> and
/// <see cref="FailureBackoffTracker"/> so song and album rate budgets and backoff windows stay
/// independent.
/// </summary>
public abstract class GradingBackgroundServiceBase<TItem>(
    GradingChannelBase<TItem> channel,
    QualityGradingProgressTracker progressTracker,
    IOptionsMonitor<QualityGradingOptions> options,
    ILogger logger) : BackgroundService
{
    private readonly RequestRateGate _rateGate = new();
    private int _warnedNotConfigured;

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

    protected abstract string ServiceLabel { get; }
    protected abstract string EntityLabel { get; }

    protected abstract bool IsAutoGradeEnabled(QualityGradingOptions opts);
    protected abstract int GetItemId(TItem item);
    protected abstract Task<GradeItemOutcome> GradeItemAsync(TItem item, CancellationToken ct);
    protected abstract Task RunAutoSweepLoopAsync(CancellationToken ct);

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
