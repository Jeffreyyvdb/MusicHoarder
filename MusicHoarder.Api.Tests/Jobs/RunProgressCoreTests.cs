using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Quality;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Tests.Jobs;

public class RunProgressCoreTests
{
    [Fact]
    public void Start_NewRun_ResetsCountersAndCompletionState()
    {
        var core = new RunProgressCore();
        var firstRunId = Guid.NewGuid();
        var domainCounter = 0;

        core.Start(firstRunId, total: 5);
        core.IncrementOutcome(ref domainCounter);
        core.IncrementFailed();
        core.Complete(firstRunId);

        var secondRunId = Guid.NewGuid();
        core.Start(secondRunId, total: 3);

        Assert.True(core.TryGetSnapshot(out var snapshot));
        Assert.Equal(secondRunId, snapshot.RunId);
        Assert.Equal(3, snapshot.Total);
        Assert.Equal(0, snapshot.Processed);
        Assert.Equal(0, snapshot.Failed);
        Assert.False(snapshot.IsComplete);
        Assert.Null(snapshot.CompletedAt);
    }

    [Fact]
    public void Complete_MismatchedRunId_IsIgnored()
    {
        var core = new RunProgressCore();
        var runId = Guid.NewGuid();
        core.Start(runId, total: 2);

        core.Complete(Guid.NewGuid());

        Assert.True(core.TryGetSnapshot(out var snapshot));
        Assert.False(snapshot.IsComplete);
        Assert.Null(snapshot.CompletedAt);
    }

    [Fact]
    public void QualityGradingProgressTracker_PreservesLastErrorAcrossCyclesAndClearsOnGraded()
    {
        var tracker = new QualityGradingProgressTracker();
        tracker.StartCycle(Guid.NewGuid(), total: 2);
        tracker.RecordError("timeout", "provider timed out");

        tracker.StartCycle(Guid.NewGuid(), total: 1);
        Assert.Equal("timeout", tracker.GetLastError()?.Code);

        tracker.IncrementGraded();
        Assert.Null(tracker.GetLastError());
    }
}
