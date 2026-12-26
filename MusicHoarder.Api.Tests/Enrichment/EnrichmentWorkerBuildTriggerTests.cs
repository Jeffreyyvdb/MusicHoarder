using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

/// <summary>
/// No build fires while a second item is in flight; the one build when the channel drains is
/// covered by <see cref="EnrichmentPipelineChannelPropertyTests"/>.
/// </summary>
public class EnrichmentWorkerBuildTriggerTests
{
    [Theory]
    [InlineData(EnrichmentOutcome.Matched)]
    [InlineData(EnrichmentOutcome.NeedsReview)]
    [InlineData(EnrichmentOutcome.Failed)]
    [InlineData(EnrichmentOutcome.Skipped)]
    public async Task Worker_DoesNotTriggerBuild_MidCycle(EnrichmentOutcome outcome)
    {
        var jobs = new JobManager();
        var channel = new EnrichmentPipelineChannel(jobs, new EnrichmentProgressTracker());
        var orchestrator = new GatedOrchestrator(outcome);
        await using var harness = StartWorker(jobs, channel, orchestrator);

        // Two items, concurrency 1: the first is processed, the second blocks on the gate — so the
        // enrich cycle is still in flight (its drain trigger cannot have fired yet).
        channel.EnqueueRange([1, 2]);
        await orchestrator.SecondStarted; // first song fully processed; cycle still in flight

        Assert.Equal("Running", jobs.GetStepSnapshot(JobType.Enrich).Status); // cycle not drained
        Assert.Equal("Idle", jobs.GetStepSnapshot(JobType.Build).Status);     // no per-song build
        Assert.False(jobs.BuildTriggers.TryRead(out _));

        orchestrator.Release();
    }

    private static WorkerHarness StartWorker(JobManager jobs, EnrichmentPipelineChannel channel, IEnrichmentOrchestrator orchestrator)
    {
        var opts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
            AutoStartPipeline = false, // manual/preview mode: only the always-on workers run
            EnrichmentWorkerConcurrency = 1,
        });

        var service = new EnrichmentBackgroundService(
            null! /* the Matched path never opens a scope */,
            jobs,
            new EnrichmentProgressTracker(),
            channel,
            orchestrator,
            opts,
            NullLogger<EnrichmentBackgroundService>.Instance);

        var cts = new CancellationTokenSource();
        service.StartAsync(cts.Token);
        return new WorkerHarness(service, cts);
    }

    private sealed class WorkerHarness(EnrichmentBackgroundService service, CancellationTokenSource cts) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            cts.Cancel();
            try { await service.StopAsync(CancellationToken.None); } catch { /* shutting down */ }
            cts.Dispose();
        }
    }

    /// <summary>
    /// Returns <paramref name="outcome"/> for the first song immediately, then blocks every later
    /// song on a gate so the enrich cycle stays in flight. <see cref="SecondStarted"/> completes once
    /// the second song's processing begins — i.e. the first song (and its build trigger) is done.
    /// </summary>
    private sealed class GatedOrchestrator(EnrichmentOutcome outcome) : IEnrichmentOrchestrator
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _secondStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _count;

        public Task SecondStarted => _secondStarted.Task;
        public void Release() => _gate.TrySetResult();

        public async Task<EnrichmentOutcome> ProcessSongAsync(int songId, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _count) >= 2)
            {
                _secondStarted.TrySetResult();
                await _gate.Task.WaitAsync(ct);
            }
            return outcome;
        }

        public Task<IReadOnlySet<EnrichmentProvider>> GetEnabledProviderEnumsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlySet<EnrichmentProvider>>(new HashSet<EnrichmentProvider>());

        public Task<IReadOnlySet<EnrichmentProvider>> GetApplicableProvidersAsync(
            SongMetadata song, CancellationToken ct = default) => GetEnabledProviderEnumsAsync(ct);

        public Task<bool> FetchLyricsForSongAsync(int songId, CancellationToken ct = default) => Task.FromResult(false);

        public Task<bool> RecheckLyricsForSongAsync(int songId, bool force = false, CancellationToken ct = default)
            => Task.FromResult(false);
    }
}
