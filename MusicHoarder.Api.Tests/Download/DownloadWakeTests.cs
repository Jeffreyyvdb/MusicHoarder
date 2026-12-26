using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Settings;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>
/// A request from an account other than the library owner wakes the download worker instead of
/// starting its job: the worker looks again at once, as it would on its idle poll, and starts or
/// resumes nothing by being woken.
/// </summary>
public sealed class DownloadWakeTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public void A_wake_starts_no_job_and_leaves_a_pause_in_place()
    {
        var jobs = new JobManager();
        jobs.PauseStep(JobType.Download);

        jobs.WakeDownloads();
        jobs.WakeDownloads();

        Assert.True(jobs.IsStepPaused(JobType.Download));
        Assert.False(jobs.DownloadTriggers.TryRead(out _));
        Assert.NotEqual("Running", jobs.GetStepSnapshot(JobType.Download).Status);
        Assert.True(jobs.DownloadWakes.TryRead(out _));
        Assert.False(jobs.DownloadWakes.TryRead(out _));
    }

    [Fact]
    public async Task A_woken_worker_looks_again_before_its_idle_poll_and_keeps_to_auto_download_being_off()
    {
        var jobs = new JobManager();
        var settings = new CountingSettings();
        var worker = new DownloadBackgroundService(
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            jobs,
            new DownloadProgressTracker(),
            new TestOwnerLookupService(),
            new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions
            {
                EnableWishlistDownloads = true,
                DownloadDirectory = Path.Combine(Path.GetTempPath(), $"mh-wake-{Guid.NewGuid():N}"),
                DownloadIdleDelaySeconds = 3600,
            }),
            settings,
            NullLogger<DownloadBackgroundService>.Instance);

        await worker.StartAsync(default);
        try
        {
            await settings.ReadAsync(1).WaitAsync(Patience);

            jobs.WakeDownloads();

            await settings.ReadAsync(2).WaitAsync(Patience);
            Assert.Equal("Idle", jobs.GetStepSnapshot(JobType.Download).Status);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_arrives_during_an_idle_wait_is_still_there_for_the_next_pass(bool wake)
    {
        var jobs = new JobManager();
        var waiting = DownloadBackgroundService.WaitForWorkAsync(jobs, TimeSpan.FromHours(1), default);

        if (wake)
        {
            jobs.WakeDownloads();
            await waiting.WaitAsync(Patience);
            Assert.True(jobs.DownloadWakes.TryRead(out _));
        }
        else
        {
            Assert.True(jobs.TryStartJob(JobType.Download, out var jobId, out _));
            await waiting.WaitAsync(Patience);
            Assert.True(jobs.DownloadTriggers.TryRead(out var triggered));
            Assert.Equal(jobId, triggered);
        }
    }

    /// <summary>Auto-download off, and a count of how often the worker asked: once per look for work.</summary>
    private sealed class CountingSettings : IRuntimeSettingsService
    {
        private readonly FakeRuntimeSettings _inner = new();
        private readonly Lock _gate = new();
        private readonly List<(int Count, TaskCompletionSource Reached)> _waiting = [];
        private int _reads;

        public Task ReadAsync(int times)
        {
            lock (_gate)
            {
                if (_reads >= times) return Task.CompletedTask;
                var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiting.Add((times, reached));
                return reached.Task;
            }
        }

        public Task<EffectiveSettings> GetAsync(CancellationToken ct = default)
        {
            lock (_gate)
            {
                _reads++;
                foreach (var (_, reached) in _waiting.Where(w => w.Count <= _reads))
                    reached.TrySetResult();
            }
            return _inner.GetAsync(ct);
        }

        public Task<EffectiveSettings> UpdateAsync(RuntimeSettingsUpdate update, CancellationToken ct = default) =>
            _inner.UpdateAsync(update, ct);
    }
}

/// <summary>
/// Measures what the process still holds after many idle polls, so it runs alone: another test
/// allocating at the same time would be counted too.
/// </summary>
[Collection(nameof(DownloadIdleWaitMemoryTests))]
public sealed class DownloadIdleWaitMemoryTests
{
    [Fact]
    public async Task An_idle_wait_that_times_out_leaves_nothing_waiting_on_the_channels()
    {
        var jobs = new JobManager();
        using var stopping = new CancellationTokenSource();
        const int polls = 20_000;

        await DownloadBackgroundService.WaitForWorkAsync(jobs, TimeSpan.Zero, stopping.Token);
        var before = GC.GetTotalMemory(forceFullCollection: true);
        for (var i = 0; i < polls; i++)
            await DownloadBackgroundService.WaitForWorkAsync(jobs, TimeSpan.Zero, stopping.Token);
        var retained = GC.GetTotalMemory(forceFullCollection: true) - before;

        Assert.True(retained < polls * 16, $"{retained} bytes still held after {polls} idle polls");
    }
}

[CollectionDefinition(nameof(DownloadIdleWaitMemoryTests), DisableParallelization = true)]
public sealed class DownloadIdleWaitMemoryCollection;
