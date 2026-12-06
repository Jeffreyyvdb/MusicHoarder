using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Pipeline;

namespace MusicHoarder.Api.Tests.Library;

/// <summary>
/// A started build runs under the Build step's own cancellation: pausing Build stops it, and pausing
/// another step that happens to be running at the same time (Enrich here) leaves it alone.
/// </summary>
public sealed class LibraryBuilderBackgroundServiceTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Pausing_build_stops_a_started_build_while_enrich_is_running()
    {
        await using var run = await StartBuildBesideEnrichAsync();

        run.Jobs.PauseStep(JobType.Build);

        Assert.True(run.BuildToken.IsCancellationRequested, "the build kept running after Build was paused");
        // A paused step reads "Paused" once its run has ended.
        await WaitForStatusAsync(run.Jobs, JobType.Build, "Paused");
    }

    [Fact]
    public async Task Pausing_enrich_leaves_a_started_build_running()
    {
        await using var run = await StartBuildBesideEnrichAsync();

        run.Jobs.PauseStep(JobType.Enrich);

        Assert.False(run.BuildToken.IsCancellationRequested, "pausing Enrich cancelled the build");
        Assert.Equal("Running", run.Jobs.GetStepSnapshot(JobType.Build).Status);
    }

    private static async Task WaitForStatusAsync(JobManager jobs, JobType step, string status)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (jobs.GetStepSnapshot(step).Status != status)
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"{step} stayed {jobs.GetStepSnapshot(step).Status}, expected {status}");
            await Task.Delay(10);
        }
    }

    private static async Task<BuildRun> StartBuildBesideEnrichAsync()
    {
        var jobs = new JobManager();
        // Enrich comes before Build in the step order, so a worker that takes "the first running
        // step's token" instead of its own picks up Enrich's.
        Assert.True(jobs.TryStartJob(JobType.Enrich, out _, out _));
        Assert.True(jobs.TryStartJob(JobType.Build, out _, out _));

        var builder = new BlockingBuilder();
        var services = new ServiceCollection()
            .AddSingleton<ILibraryBuilderService>(builder)
            .BuildServiceProvider();
        var worker = new LibraryBuilderBackgroundService(
            services.GetRequiredService<IServiceScopeFactory>(),
            jobs,
            new LibraryBuilderProgressTracker(),
            new AllAvailable(),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "/source",
                DestinationDirectory = "/dest",
                AutoStartPipeline = false,
                EnableAlbumIdentityReconciliation = false,
                EnableAlbumSplitSelfHeal = false,
                EnableArtistCreditSelfHeal = false,
                EnableArtistCreditRepairSelfHeal = false,
                LibraryBuilderIdleDelaySeconds = 3600,
            }),
            NullLogger<LibraryBuilderBackgroundService>.Instance);

        var run = new BuildRun(jobs, worker, services, default);
        await worker.StartAsync(default);
        try
        {
            return run with { BuildToken = await builder.Started.Task.WaitAsync(Patience) };
        }
        catch
        {
            await run.DisposeAsync();
            throw;
        }
    }

    private sealed record BuildRun(
        JobManager Jobs,
        LibraryBuilderBackgroundService Worker,
        ServiceProvider Services,
        CancellationToken BuildToken) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            // Release a still-running build through its step too, so teardown cannot hang even if the
            // worker hands the builder the bare step token instead of one linked to its stopping token.
            Jobs.Cancel();
            await Worker.StopAsync(default);
            Worker.Dispose();
            await Services.DisposeAsync();
        }
    }

    /// <summary>Hands its first batch's token to the test and holds the batch until that token is cancelled.</summary>
    private sealed class BlockingBuilder : ILibraryBuilderService
    {
        public TaskCompletionSource<CancellationToken> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<LibraryBuildBatchResult> ProcessNextBatchAsync(Guid runId, CancellationToken ct = default)
        {
            Started.TrySetResult(ct);
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { }
            return new LibraryBuildBatchResult(0, 0, 0, TimeSpan.Zero);
        }
    }

    private sealed class AllAvailable : IDirectoryAvailability
    {
        public DirectoryAvailabilitySnapshot Current { get; } =
            new(true, true, "/source", "/dest", DateTime.UtcNow);

        public Task<DirectoryAvailabilitySnapshot> ProbeNowAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Current);
    }
}
