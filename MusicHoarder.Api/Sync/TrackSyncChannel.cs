using MusicHoarder.Api.Common;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Sync;

/// <summary>
/// Singleton work queue of song ids to push to the remote instance, feeding
/// <see cref="TrackSyncBackgroundService"/>. Deliberately independent of <c>JobManager</c>: sync is
/// a long-tailed network side-effect that must never starve (or be starved by) a Build run, and
/// per-track consumption doesn't fit the one-job-at-a-time model. Dedupes ids already queued or in
/// flight so the periodic sweep can re-enqueue broadly without flooding.
/// </summary>
public class TrackSyncChannel : SongIdQueue;

/// <summary>
/// Thin gate the library builder calls after a track's build commits. A no-op unless this instance
/// is configured to push, so <c>LibraryBuilderService</c> needs no sync knowledge beyond one call —
/// and only the library owner's tracks reach the channel, since sync mirrors their library.
/// </summary>
public interface ITrackSyncEnqueuer
{
    void TryEnqueue(int songId, Guid ownerUserId);
}

public sealed class TrackSyncEnqueuer(
    TrackSyncChannel channel,
    IOptionsMonitor<SyncOptions> options) : ITrackSyncEnqueuer
{
    public void TryEnqueue(int songId, Guid ownerUserId)
    {
        if (!options.CurrentValue.IsPushConfigured)
            return;
        if (!LibraryOwner.Owns(ownerUserId))
            return;
        channel.Enqueue(songId);
    }
}
