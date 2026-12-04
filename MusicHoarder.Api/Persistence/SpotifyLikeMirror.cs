using System.ComponentModel.DataAnnotations;

namespace MusicHoarder.Api.Persistence;

/// <summary>
/// What the Spotify like mirror knows about one of the library owner's songs. A table of its own, because
/// the same columns on <see cref="SongMetadata"/> would move its list and name versions.
/// </summary>
/// <remarks>
/// A row describes one Spotify account at a time: <see cref="SpotifyTrackId"/>, <see cref="LastSyncedLiked"/>
/// and <see cref="PendingLiked"/> all refer to <see cref="SpotifyAccountId"/>. The track id is written only
/// together with the account, through <see cref="Intend"/> or <see cref="Agree"/>, never by a lookup on its
/// own: a base that named one track while the id next to it named another is how an unlike removed the
/// wrong track.
/// </remarks>
public class SpotifyLikeMirror
{
    public int Id { get; set; }

    public Guid OwnerUserId { get; set; }

    public int SongId { get; set; }

    public SongMetadata? Song { get; set; }

    [MaxLength(128)]
    public string? SpotifyAccountId { get; set; }

    /// <summary>The track <see cref="LastSyncedLiked"/> and <see cref="PendingLiked"/> are about.</summary>
    [MaxLength(64)]
    public string? SpotifyTrackId { get; set; }

    /// <summary>The merge base: the like state both sides held at the last sync with <see cref="SpotifyAccountId"/>.</summary>
    public bool? LastSyncedLiked { get; set; }

    /// <summary>
    /// The state a write to Spotify was sent to reach, stored before the call and cleared once its outcome
    /// is known. Still set at the start of a sweep, the reply was lost or the process died, so Spotify is
    /// asked what it holds before anything is decided.
    /// </summary>
    public bool? PendingLiked { get; set; }

    /// <summary>When Spotify's catalog last answered that it has no track for this song.</summary>
    public DateTime? ResolveAttemptedAtUtc { get; set; }

    public DateTime UpdatedAtUtc { get; set; }

    /// <summary>The like state agreed with <paramref name="accountId"/>, or null when the row is about another account or none.</summary>
    public bool? BaseFor(string accountId) => SpotifyAccountId == accountId ? LastSyncedLiked : null;

    public bool IsPendingFor(string accountId) => SpotifyAccountId == accountId && PendingLiked is not null;

    /// <summary>Records a write about to be sent. Save it before calling Spotify.</summary>
    public void Intend(string accountId, string trackId, bool liked, DateTime now)
    {
        if (SpotifyAccountId != accountId)
            LastSyncedLiked = null;
        SpotifyAccountId = accountId;
        SpotifyTrackId = trackId;
        PendingLiked = liked;
        UpdatedAtUtc = now;
    }

    /// <summary>Records what the row's account holds for its track, whether a write put it there or Spotify said so.</summary>
    public void Settle(bool liked, DateTime now)
    {
        LastSyncedLiked = liked;
        PendingLiked = null;
        UpdatedAtUtc = now;
    }

    /// <summary>Records a state the account already holds for a track, with no write needed.</summary>
    public void Agree(string accountId, string trackId, bool liked, DateTime now)
    {
        Intend(accountId, trackId, liked, now);
        Settle(liked, now);
    }

    /// <summary>Drops a write Spotify refused outright: nothing changed there, so the base stands.</summary>
    public void Withdraw(DateTime now)
    {
        PendingLiked = null;
        UpdatedAtUtc = now;
    }
}
