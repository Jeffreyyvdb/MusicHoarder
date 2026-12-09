using MusicHoarder.Api.Jobs;

namespace MusicHoarder.Api.Library;

/// <summary>
/// Thread-safe singleton that tracks the progress of the most recent library build run.
/// Follows the same pattern as <see cref="MusicHoarder.Api.Scanner.ScanProgressTracker"/>
/// and <see cref="MusicHoarder.Api.Enrichment.EnrichmentProgressTracker"/>.
/// </summary>
public class LibraryBuilderProgressTracker
{
    private readonly RunProgressCore _core = new();
    private int _built;

    public BuildState? GetCurrent()
    {
        if (!_core.TryGetSnapshot(out var s)) return null;

        return new BuildState(
            s.RunId,
            s.Total,
            s.Processed,
            _built,
            s.Failed,
            s.IsComplete,
            s.StartedAt,
            s.CompletedAt);
    }

    public void StartRun(Guid runId, int totalTracks = 0)
    {
        _core.Start(runId, totalTracks);
        _built = 0;
    }

    public void AddTotal(int count) => _core.AddToTotal(count);

    public void IncrementBuilt() => _core.IncrementOutcome(ref _built);

    public void IncrementFailed() => _core.IncrementFailed();

    public void CompleteRun(Guid runId) => _core.Complete(runId);
}

public record BuildState(
    Guid RunId,
    int TotalTracks,
    int Processed,
    int Built,
    int Failed,
    bool IsComplete,
    DateTime StartedAt,
    DateTime? CompletedAt);
