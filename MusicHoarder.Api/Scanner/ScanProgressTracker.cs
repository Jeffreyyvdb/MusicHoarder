using MusicHoarder.Api.Jobs;

namespace MusicHoarder.Api.Scanner;

/// <summary>
/// Thread-safe singleton that holds the most recent scan state so it can be
/// surfaced by a status endpoint without touching the database.
/// </summary>
public class ScanProgressTracker
{
    // Separate int fields so individual increments can use Interlocked without
    // constructing a new record on every update.
    private readonly RunProgressCore _core = new();
    private int _newFiles;
    private int _changedFiles;
    private int _skippedFiles;

    public ScanState? GetCurrent()
    {
        if (!_core.TryGetSnapshot(out var s)) return null;

        return new ScanState(
            s.RunId,
            s.Total,
            s.Processed,
            _newFiles,
            _changedFiles,
            _skippedFiles,
            s.Failed,
            s.IsComplete,
            s.StartedAt,
            s.CompletedAt);
    }

    public void Start(Guid scanId, int totalFiles)
    {
        _core.Start(scanId, totalFiles);
        _newFiles = 0;
        _changedFiles = 0;
        _skippedFiles = 0;
    }

    public void IncrementNew() => _core.IncrementOutcome(ref _newFiles);

    public void IncrementChanged() => _core.IncrementOutcome(ref _changedFiles);

    public void IncrementSkipped() => Interlocked.Increment(ref _skippedFiles);

    public void AddSkipped(int count) => Interlocked.Add(ref _skippedFiles, count);

    public void IncrementFailed() => _core.IncrementFailed();

    public void Complete(Guid scanId) => _core.Complete(scanId);
}

public record ScanState(
    Guid ScanId,
    int TotalFiles,
    int Processed,
    int NewFiles,
    int ChangedFiles,
    int SkippedFiles,
    int FailedFiles,
    bool IsComplete,
    DateTime StartedAt,
    DateTime? CompletedAt);
