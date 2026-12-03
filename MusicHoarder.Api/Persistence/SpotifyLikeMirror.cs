using System.ComponentModel.DataAnnotations;

namespace MusicHoarder.Api.Persistence;

/// <summary>
/// What the Spotify like mirror knows about one of the library owner's songs: which Spotify track it
/// stands for and the like state MusicHoarder and the owner's Spotify account last agreed on. A table of
/// its own, because the same columns on <see cref="SongMetadata"/> would move its list and name versions.
/// </summary>
public class SpotifyLikeMirror
{
    public int Id { get; set; }

    public Guid OwnerUserId { get; set; }

    public int SongId { get; set; }

    public SongMetadata? Song { get; set; }

    /// <summary>The Spotify account <see cref="LastSyncedLiked"/> was agreed with. Another account makes the base unknown.</summary>
    [MaxLength(128)]
    public string? SpotifyAccountId { get; set; }

    /// <summary>The resolved track. Null when nothing identified the song on Spotify.</summary>
    [MaxLength(64)]
    public string? SpotifyTrackId { get; set; }

    /// <summary>The merge base: the like state both sides held at the last sync with <see cref="SpotifyAccountId"/>.</summary>
    public bool? LastSyncedLiked { get; set; }

    public DateTime? ResolveAttemptedAtUtc { get; set; }

    public DateTime UpdatedAtUtc { get; set; }
}
