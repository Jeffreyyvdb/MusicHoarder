using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Quality;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Tests.Jobs;

public class RunProgressCoreTests
{
    [Fact]
    public void TryGetSnapshot_BeforeStart_ReturnsFalseAndDefaultSnapshot()
    {
        var core = new RunProgressCore();

        var hasSnapshot = core.TryGetSnapshot(out var snapshot);

        Assert.False(hasSnapshot);
        Assert.Equal(default, snapshot);
    }

    [Fact]
    public void Start_InitializesRunStateAndTimestamps()
    {
        var core = new RunProgressCore();
        var runId = Guid.NewGuid();
        var before = DateTime.UtcNow;

        core.Start(runId, total: 12);

        var after = DateTime.UtcNow;
        Assert.True(core.TryGetSnapshot(out var snapshot));
        Assert.Equal(runId, snapshot.RunId);
        Assert.Equal(12, snapshot.Total);
        Assert.Equal(0, snapshot.Processed);
        Assert.Equal(0, snapshot.Failed);
        Assert.False(snapshot.IsComplete);
        Assert.InRange(snapshot.StartedAt, before, after);
        Assert.Null(snapshot.CompletedAt);
    }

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
    public void IncrementOutcome_AndIncrementFailed_UpdateProcessedAndDomainCounters()
    {
        var core = new RunProgressCore();
        var runId = Guid.NewGuid();
        var succeeded = 0;

        core.Start(runId, total: 10);
        core.IncrementOutcome(ref succeeded);
        core.IncrementOutcome(ref succeeded);
        core.IncrementFailed();

        Assert.True(core.TryGetSnapshot(out var snapshot));
        Assert.Equal(2, succeeded);
        Assert.Equal(3, snapshot.Processed);
        Assert.Equal(1, snapshot.Failed);
    }

    [Fact]
    public void AddToTotal_GrowsTotalMidFlight()
    {
        var core = new RunProgressCore();
        core.Start(Guid.NewGuid(), total: 4);

        core.AddToTotal(6);
        core.AddToTotal(2);

        Assert.True(core.TryGetSnapshot(out var snapshot));
        Assert.Equal(12, snapshot.Total);
    }

    [Fact]
    public void Complete_MatchingRunId_MarksRunCompleteWithTimestamp()
    {
        var core = new RunProgressCore();
        var runId = Guid.NewGuid();
        core.Start(runId, total: 2);

        var before = DateTime.UtcNow;
        core.Complete(runId);
        var after = DateTime.UtcNow;

        Assert.True(core.TryGetSnapshot(out var snapshot));
        Assert.True(snapshot.IsComplete);
        Assert.NotNull(snapshot.CompletedAt);
        Assert.InRange(snapshot.CompletedAt.Value, before, after);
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

    [Fact]
    public void ScanProgressTracker_SkippedUpdates_DoNotIncrementProcessed()
    {
        var tracker = new ScanProgressTracker();
        tracker.Start(Guid.NewGuid(), totalFiles: 10);

        tracker.IncrementSkipped();
        tracker.AddSkipped(3);

        var state = tracker.GetCurrent();
        Assert.NotNull(state);
        Assert.Equal(0, state.Processed);
        Assert.Equal(4, state.SkippedFiles);
    }

    [Fact]
    public void LibraryBuilderProgressTracker_StartRun_DefaultsTotalTracksToZero()
    {
        var tracker = new LibraryBuilderProgressTracker();
        var runId = Guid.NewGuid();

        tracker.StartRun(runId);

        var state = tracker.GetCurrent();
        Assert.NotNull(state);
        Assert.Equal(runId, state.RunId);
        Assert.Equal(0, state.TotalTracks);
    }
}
