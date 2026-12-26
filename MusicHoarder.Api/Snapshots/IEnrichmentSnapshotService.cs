using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Snapshots;

/// <summary>
/// Captures point-in-time, library-wide snapshots of enrichment-pipeline quality so changes to the
/// pipeline (new providers, tweaked thresholds, a different AI model, …) can be tracked on a timeline
/// and diffed for per-song regressions. See <see cref="EnrichmentSnapshot"/>.
/// </summary>
public interface IEnrichmentSnapshotService
{
    /// <summary>
    /// Returns the snapshot for the current version and configuration, created or refreshed in place,
    /// or <c>null</c> when that snapshot already has the same metrics.
    /// </summary>
    Task<EnrichmentSnapshot?> CaptureAsync(
        Guid ownerId, SnapshotTrigger trigger, string? triggerLabel, CancellationToken ct = default);
}
