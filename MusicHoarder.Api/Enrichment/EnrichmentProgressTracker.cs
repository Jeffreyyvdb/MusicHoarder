using MusicHoarder.Api.Jobs;

namespace MusicHoarder.Api.Enrichment;

/// <summary>
/// Thread-safe holder for the latest enrichment run state.
/// </summary>
public class EnrichmentProgressTracker
{
    private readonly RunProgressCore _core = new();
    private int _enriched;
    private int _needsReview;

    public EnrichmentState? GetCurrent()
    {
        if (!_core.TryGetSnapshot(out var s)) return null;

        return new EnrichmentState(
            s.RunId,
            s.Total,
            s.Processed,
            _enriched,
            s.Failed,
            _needsReview,
            s.IsComplete,
            s.StartedAt,
            s.CompletedAt);
    }

    /// <summary>Grow the current cycle's denominator when more items are enqueued mid-flight.</summary>
    public void AddToTotal(int count) => _core.AddToTotal(count);

    public void StartCycle(Guid runId, int totalTracks)
    {
        _core.Start(runId, totalTracks);
        _enriched = 0;
        _needsReview = 0;
    }

    public void IncrementEnriched() => _core.IncrementOutcome(ref _enriched);

    public void IncrementNeedsReview() => _core.IncrementOutcome(ref _needsReview);

    public void IncrementFailed() => _core.IncrementFailed();

    public void CompleteCycle(Guid runId) => _core.Complete(runId);
}

public record EnrichmentState(
    Guid RunId,
    int TotalTracks,
    int Processed,
    int Enriched,
    int Failed,
    int NeedsReview,
    bool IsComplete,
    DateTime StartedAt,
    DateTime? CompletedAt);
