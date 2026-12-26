namespace MusicHoarder.Api.Jobs;

/// <summary>
/// Shared thread-safe lifecycle state for background pipeline progress trackers.
/// </summary>
internal sealed class RunProgressCore
{
    private Guid _runId;
    private int _total;
    private int _processed;
    private int _failed;
    private bool _isComplete;
    private DateTime _startedAt;
    private DateTime? _completedAt;

    public bool TryGetSnapshot(out RunLifecycleSnapshot snapshot)
    {
        var id = _runId;
        if (id == Guid.Empty)
        {
            snapshot = default;
            return false;
        }

        snapshot = new RunLifecycleSnapshot(
            id,
            _total,
            _processed,
            _failed,
            _isComplete,
            _startedAt,
            _completedAt);
        return true;
    }

    public void Start(Guid runId, int total)
    {
        _runId = runId;
        _total = total;
        _processed = 0;
        _failed = 0;
        _isComplete = false;
        _startedAt = DateTime.UtcNow;
        _completedAt = null;
    }

    public void AddToTotal(int count) => Interlocked.Add(ref _total, count);

    public void IncrementOutcome(ref int counter)
    {
        Interlocked.Increment(ref _processed);
        Interlocked.Increment(ref counter);
    }

    public void IncrementFailed()
    {
        Interlocked.Increment(ref _processed);
        Interlocked.Increment(ref _failed);
    }

    /// <summary>Moves one item already processed from <paramref name="counter"/> to the failures.</summary>
    public void TurnIntoFailed(ref int counter)
    {
        Interlocked.Decrement(ref counter);
        Interlocked.Increment(ref _failed);
    }

    public void Complete(Guid runId)
    {
        if (_runId != runId) return;
        _isComplete = true;
        _completedAt = DateTime.UtcNow;
    }
}

internal readonly record struct RunLifecycleSnapshot(
    Guid RunId,
    int Total,
    int Processed,
    int Failed,
    bool IsComplete,
    DateTime StartedAt,
    DateTime? CompletedAt);
