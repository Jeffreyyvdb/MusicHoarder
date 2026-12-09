using MusicHoarder.Api.Jobs;

namespace MusicHoarder.Api.Quality;

/// <summary>Thread-safe snapshot of the current AI grading run (manual batch or auto sweep).</summary>
public class QualityGradingProgressTracker
{
    private readonly RunProgressCore _core = new();
    private int _graded;
    private int _skipped;

    // Last grading error, kept independent of the per-cycle counters so it survives across runs
    // (the auto-sweep starts a new cycle each pass). Cleared on the next successful grade.
    private QualityGradingError? _lastError;

    public QualityGradingState? GetCurrent()
    {
        if (!_core.TryGetSnapshot(out var s)) return null;
        return new QualityGradingState(
            s.RunId, s.Total, s.Processed, _graded, _skipped, s.Failed, s.IsComplete, s.StartedAt, s.CompletedAt);
    }

    public void StartCycle(Guid runId, int total)
    {
        _core.Start(runId, total);
        _graded = 0;
        _skipped = 0;
    }

    public void AddToTotal(int count) => _core.AddToTotal(count);

    public void IncrementGraded()
    {
        _core.IncrementOutcome(ref _graded);
        // A fresh success means grading works again — clear any lingering error.
        Interlocked.Exchange(ref _lastError, null);
    }

    public void IncrementSkipped() => _core.IncrementOutcome(ref _skipped);

    public void IncrementFailed() => _core.IncrementFailed();

    public void CompleteCycle(Guid runId) => _core.Complete(runId);

    /// <summary>Records the most recent grading failure so the UI can surface why grading stalled.</summary>
    public void RecordError(string code, string? message) =>
        Interlocked.Exchange(ref _lastError, new QualityGradingError(code, message, DateTime.UtcNow));

    public QualityGradingError? GetLastError() => _lastError;
}

public record QualityGradingError(string Code, string? Message, DateTime AtUtc);

public record QualityGradingState(
    Guid RunId,
    int Total,
    int Processed,
    int Graded,
    int Skipped,
    int Failed,
    bool IsComplete,
    DateTime StartedAt,
    DateTime? CompletedAt);
