using MusicHoarder.Api.Common;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Navidrome;

/// <summary>
/// Singleton queue of song ids to push to Navidrome immediately after a like toggles, so the star
/// shows up without waiting for the periodic sweep. Dedupes ids already queued. The
/// periodic <see cref="NavidromeLikeSyncBackgroundService"/> sweep is the backstop and owns the
/// Navidrome → MH direction.
/// </summary>
public sealed class NavidromeLikeSyncChannel : SongIdQueue;

/// <summary>
/// Thin gate the like endpoint calls after a toggle commits. A no-op unless Navidrome is configured
/// and the song is the library owner's: Navidrome serves their library, so nobody else's likes leave
/// the instance.
/// </summary>
public interface INavidromeLikeEnqueuer
{
    void TryEnqueue(int songId, Guid ownerUserId);
}

public sealed class NavidromeLikeEnqueuer(
    NavidromeLikeSyncChannel channel,
    IOptionsMonitor<NavidromeOptions> options) : INavidromeLikeEnqueuer
{
    public void TryEnqueue(int songId, Guid ownerUserId)
    {
        if (!options.CurrentValue.HasConnection) return;
        if (!LibraryOwner.Owns(ownerUserId)) return;
        channel.Enqueue(songId);
    }
}
