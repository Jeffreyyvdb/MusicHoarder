using MusicHoarder.Api.Jobs;

namespace MusicHoarder.Api.Tests.Jobs;

public class JobManagerTests
{
    [Fact]
    public void PauseStep_PreventsAutoJobs_UntilResumed()
    {
        var manager = new JobManager();

        manager.PauseStep(JobType.Scan);

        var startedWhilePaused = manager.TryRegisterAutoJob(JobType.Scan, Guid.NewGuid(), out var pausedToken);
        var pausedSnapshot = manager.GetStepSnapshot(JobType.Scan);

        Assert.False(startedWhilePaused);
        Assert.Equal(CancellationToken.None, pausedToken);
        Assert.Equal("Paused", pausedSnapshot.Status);
        Assert.True(pausedSnapshot.IsPaused);

        manager.ResumeStep(JobType.Scan);
        var startedAfterResume = manager.TryRegisterAutoJob(JobType.Scan, Guid.NewGuid(), out _);

        Assert.True(startedAfterResume);
    }

    [Fact]
    public void TryStartJob_ClearsPausedState_AndQueuesTrigger()
    {
        var manager = new JobManager();
        manager.PauseStep(JobType.Fingerprint);

        var started = manager.TryStartJob(JobType.Fingerprint, out var jobId, out var cancellationToken);
        var duplicateStart = manager.TryStartJob(JobType.Fingerprint, out _, out _);
        var triggerRead = manager.FingerprintTriggers.TryRead(out var queuedId);
        var snapshot = manager.GetStepSnapshot(JobType.Fingerprint);

        Assert.True(started);
        Assert.False(duplicateStart);
        Assert.NotEqual(Guid.Empty, jobId);
        Assert.True(triggerRead);
        Assert.Equal(jobId, queuedId);
        Assert.False(cancellationToken.IsCancellationRequested);
        Assert.False(manager.IsStepPaused(JobType.Fingerprint));
        Assert.Equal("Running", snapshot.Status);
        Assert.False(snapshot.IsPaused);
    }

    [Fact]
    public void TryStartJobUnlessPaused_LeavesAPausedStepPaused_AndStartsAnIdleOneOnce()
    {
        var manager = new JobManager();
        manager.PauseStep(JobType.Fingerprint);

        Assert.False(manager.TryStartJobUnlessPaused(JobType.Fingerprint, out var refused));
        Assert.Equal(Guid.Empty, refused);
        Assert.True(manager.IsStepPaused(JobType.Fingerprint));
        Assert.False(manager.FingerprintTriggers.TryRead(out _));

        manager.ResumeStep(JobType.Fingerprint);
        Assert.True(manager.TryStartJobUnlessPaused(JobType.Fingerprint, out var jobId));
        Assert.False(manager.TryStartJobUnlessPaused(JobType.Fingerprint, out _));
        Assert.True(manager.FingerprintTriggers.TryRead(out var queuedId));
        Assert.Equal(jobId, queuedId);
        Assert.Equal("Running", manager.GetStepSnapshot(JobType.Fingerprint).Status);
    }

    [Fact]
    public async Task TryStartJobUnlessPaused_NeverClearsAPauseMadeWhileItRuns()
    {
        for (var i = 0; i < 2_000; i++)
        {
            var manager = new JobManager();
            using var go = new Barrier(2);
            var pause = Task.Run(() => { go.SignalAndWait(); manager.PauseStep(JobType.Fingerprint); });
            var trigger = Task.Run(() => { go.SignalAndWait(); manager.TryStartJobUnlessPaused(JobType.Fingerprint, out _); });
            await Task.WhenAll(pause, trigger);

            Assert.True(manager.IsStepPaused(JobType.Fingerprint));
        }
    }

    [Fact]
    public void TryStartJob_SameStepAlreadyRunning_ReturnsFalse()
    {
        var manager = new JobManager();

        var started = manager.TryStartJob(JobType.Scan, out var firstJobId, out var firstToken);
        var startedAgain = manager.TryStartJob(JobType.Scan, out var secondJobId, out var secondToken);

        Assert.True(started);
        Assert.NotEqual(Guid.Empty, firstJobId);
        Assert.True(firstToken.CanBeCanceled);
        Assert.False(startedAgain);
        Assert.Equal(Guid.Empty, secondJobId);
        Assert.False(secondToken.CanBeCanceled);
        Assert.Equal("Running", manager.GetStepSnapshot(JobType.Scan).Status);
    }

    [Fact]
    public void TryStartJob_DifferentSteps_CanRunConcurrently()
    {
        var manager = new JobManager();

        var scanStarted = manager.TryStartJob(JobType.Scan, out _, out _);
        var enrichStarted = manager.TryStartJob(JobType.Enrich, out _, out _);

        Assert.True(scanStarted);
        Assert.True(enrichStarted);
        Assert.True(manager.IsAnyRunning());
        Assert.Equal("Running", manager.GetStepSnapshot(JobType.Scan).Status);
        Assert.Equal("Running", manager.GetStepSnapshot(JobType.Enrich).Status);
    }

    [Fact]
    public void PauseAndResume_WhenIdle_BlocksAndReenablesAutoJobs()
    {
        var manager = new JobManager();

        manager.PauseStep(JobType.Fingerprint);
        var pausedSnapshot = manager.GetStepSnapshot(JobType.Fingerprint);
        var autoWhilePaused = manager.TryRegisterAutoJob(JobType.Fingerprint, Guid.NewGuid(), out var pausedToken);

        manager.ResumeStep(JobType.Fingerprint);
        var resumedSnapshot = manager.GetStepSnapshot(JobType.Fingerprint);
        var autoAfterResume = manager.TryRegisterAutoJob(JobType.Fingerprint, Guid.NewGuid(), out var resumedToken);

        Assert.Equal("Paused", pausedSnapshot.Status);
        Assert.True(pausedSnapshot.IsPaused);
        Assert.False(autoWhilePaused);
        Assert.False(pausedToken.CanBeCanceled);

        Assert.Equal("Idle", resumedSnapshot.Status);
        Assert.False(resumedSnapshot.IsPaused);
        Assert.True(autoAfterResume);
        Assert.True(resumedToken.CanBeCanceled);
        Assert.Equal("Running", manager.GetStepSnapshot(JobType.Fingerprint).Status);
    }

    [Fact]
    public void PauseStep_WhenRunning_CancelsInFlightToken()
    {
        var manager = new JobManager();
        manager.TryStartJob(JobType.Build, out _, out var token);

        manager.PauseStep(JobType.Build);
        var snapshot = manager.GetStepSnapshot(JobType.Build);

        Assert.True(token.IsCancellationRequested);
        Assert.True(snapshot.IsPaused);
        Assert.Equal("Running", snapshot.Status);
    }

    [Fact]
    public void SignalComplete_WithMismatchedId_DoesNotMutateRunningStep()
    {
        var manager = new JobManager();
        manager.TryStartJob(JobType.Scan, out var jobId, out _);

        manager.SignalComplete(JobType.Scan, Guid.NewGuid());
        manager.SignalFailed(JobType.Scan, Guid.NewGuid());
        var stillRunning = manager.GetStepSnapshot(JobType.Scan);

        manager.SignalComplete(JobType.Scan, jobId);
        var completed = manager.GetStepSnapshot(JobType.Scan);

        Assert.Equal("Running", stillRunning.Status);
        Assert.Equal("Completed", completed.Status);
        Assert.False(manager.IsAnyRunning());
    }

    [Fact]
    public void SignalComplete_OnlyCompletesSpecifiedStep()
    {
        var manager = new JobManager();
        manager.TryStartJob(JobType.Scan, out _, out _);
        manager.TryStartJob(JobType.Enrich, out var enrichJobId, out _);

        manager.SignalComplete(JobType.Enrich, enrichJobId);

        Assert.Equal("Running", manager.GetStepSnapshot(JobType.Scan).Status);
        Assert.Equal("Completed", manager.GetStepSnapshot(JobType.Enrich).Status);
        Assert.True(manager.IsAnyRunning());
    }

    [Fact]
    public void Cancel_ReturnsFalse_WhenNothingRunning()
    {
        var manager = new JobManager();

        var cancelled = manager.Cancel();

        Assert.False(cancelled);
    }

    [Fact]
    public void Cancel_CancelsRunningStepTokens()
    {
        var manager = new JobManager();
        manager.TryStartJob(JobType.Scan, out _, out var scanToken);
        manager.TryStartJob(JobType.Build, out _, out var buildToken);

        var cancelled = manager.Cancel();

        Assert.True(cancelled);
        Assert.True(scanToken.IsCancellationRequested);
        Assert.True(buildToken.IsCancellationRequested);
    }
    [Fact]
    public void ForcePipelineCascade_IsOneShotPerJob()
    {
        var manager = new JobManager();
        var jobId = Guid.NewGuid();

        // Unset by default.
        Assert.False(manager.ConsumeForcePipelineCascade(jobId));

        manager.MarkForcePipelineCascade(jobId);
        // First consume returns true, second returns false (one-shot).
        Assert.True(manager.ConsumeForcePipelineCascade(jobId));
        Assert.False(manager.ConsumeForcePipelineCascade(jobId));

        // A different job id is unaffected.
        manager.MarkForcePipelineCascade(jobId);
        Assert.False(manager.ConsumeForcePipelineCascade(Guid.NewGuid()));
        Assert.True(manager.ConsumeForcePipelineCascade(jobId));
    }
}
