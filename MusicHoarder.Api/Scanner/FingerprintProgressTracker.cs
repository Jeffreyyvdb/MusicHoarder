using MusicHoarder.Api.Jobs;

namespace MusicHoarder.Api.Scanner;

/// <summary>
/// Thread-safe singleton that tracks the progress of the most recent fingerprint run.
/// </summary>
public class FingerprintProgressTracker
{
    private readonly RunProgressCore _core = new();
    private int _fingerprinted;

    public FingerprintState? GetCurrent()
    {
        if (!_core.TryGetSnapshot(out var s)) return null;

        return new FingerprintState(
            s.RunId,
            s.Total,
            s.Processed,
            _fingerprinted,
            s.Failed,
            s.IsComplete,
            s.StartedAt,
            s.CompletedAt);
    }

    public void StartRun(Guid runId, int totalTracks)
    {
        _core.Start(runId, totalTracks);
        _fingerprinted = 0;
    }

    public void IncrementFingerprinted() => _core.IncrementOutcome(ref _fingerprinted);

    public void IncrementFailed() => _core.IncrementFailed();

    public void CompleteRun(Guid runId) => _core.Complete(runId);
}

public record FingerprintState(
    Guid RunId,
    int TotalTracks,
    int Processed,
    int Fingerprinted,
    int Failed,
    bool IsComplete,
    DateTime StartedAt,
    DateTime? CompletedAt);
