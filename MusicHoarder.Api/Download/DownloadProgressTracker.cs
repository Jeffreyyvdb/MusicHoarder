using MusicHoarder.Api.Jobs;

namespace MusicHoarder.Api.Download;

/// <summary>
/// Thread-safe singleton that tracks the progress of the most recent wishlist download run.
/// </summary>
public class DownloadProgressTracker
{
    private readonly RunProgressCore _core = new();
    private int _downloaded;
    private int _skipped;
    private int _notFound;

    public DownloadState? GetCurrent()
    {
        if (!_core.TryGetSnapshot(out var s)) return null;

        return new DownloadState(
            s.RunId,
            s.Total,
            s.Processed,
            _downloaded,
            _skipped,
            s.Failed,
            _notFound,
            s.IsComplete,
            s.StartedAt,
            s.CompletedAt);
    }

    public void StartRun(Guid runId, int totalItems)
    {
        _core.Start(runId, totalItems);
        _downloaded = 0;
        _skipped = 0;
        _notFound = 0;
    }

    public void IncrementDownloaded() => _core.IncrementOutcome(ref _downloaded);

    public void IncrementSkipped() => _core.IncrementOutcome(ref _skipped);

    public void IncrementFailed() => _core.IncrementFailed();

    /// <summary>A download counted as finished turned out not to be: its file could not be put in place.</summary>
    public void DownloadedBecameFailed() => _core.TurnIntoFailed(ref _downloaded);

    public void IncrementNotFound() => _core.IncrementOutcome(ref _notFound);

    public void CompleteRun(Guid runId) => _core.Complete(runId);
}

public record DownloadState(
    Guid RunId,
    int TotalItems,
    int Processed,
    int Downloaded,
    int Skipped,
    int Failed,
    int NotFound,
    bool IsComplete,
    DateTime StartedAt,
    DateTime? CompletedAt);
