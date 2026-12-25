using System.ComponentModel.DataAnnotations;

namespace MusicHoarder.Api.Persistence;

public enum ShareScope
{
    Song = 0,
    Album = 1,
    Playlist = 2,
}

/// <summary>
/// A capability link the owner hands to a friend: whoever holds the token can play the shared
/// song, album, or live playlist, and read its lyrics and basic metadata — nothing else. Unlike
/// <see cref="Auth.MagicLinkToken"/> the token is stored in plaintext: it must be re-shown and
/// re-copied from the app after creation, and it grants access to the shared audio, not to the
/// account. Revoking sets <see cref="RevokedAtUtc"/>; expiring passes <see cref="ExpiresAtUtc"/>;
/// either way the link then 404s.
/// </summary>
public class SongShare
{
    public int Id { get; set; }

    public Guid OwnerUserId { get; set; }

    public int? SongId { get; set; }

    public SongMetadata? Song { get; set; }

    public int? PlaylistId { get; set; }

    public Playlist? Playlist { get; set; }

    /// <summary>URL-safe random token (128 bits, base64url) — the whole capability.</summary>
    [MaxLength(64)]
    public required string Token { get; set; }

    public ShareScope Scope { get; set; }

    /// <summary>
    /// The presentation skin the sharer had active when creating or last re-sharing this link
    /// (e.g. "hardware" for SPEC-01, null for the default player). Re-sharing with an explicit skin
    /// updates this value on the existing active token; callers that omit skin leave it unchanged.
    /// </summary>
    [MaxLength(32)]
    public string? Skin { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime? ExpiresAtUtc { get; set; }

    public DateTime? RevokedAtUtc { get; set; }

    public bool IsActive => RevokedAtUtc is null;

    public bool IsExpiredAt(DateTime nowUtc) => ExpiresAtUtc is { } exp && exp <= nowUtc;
}
