using System.ComponentModel.DataAnnotations;
using MusicHoarder.Api.Auth;

namespace MusicHoarder.Api.Subsonic;

/// <summary>
/// A per-user revocable app token for authenticating native OpenSubsonic / Subsonic 1.16.1
/// clients on <c>/rest/*</c>. Stored encrypted at rest via <see cref="Persistence.ProtectedStringConverter"/>;
/// <see cref="TokenHash"/> holds the SHA-256 hex digest for indexed <c>apiKey</c> lookups.
/// </summary>
public sealed class SubsonicAppToken
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public User User { get; set; } = null!;

    /// <summary>
    /// The app token secret, encrypted at rest with <see cref="Persistence.ISecretColumnProtector"/>.
    /// Needed in decrypted form to verify Subsonic <c>t = md5(token + salt)</c> challenges.
    /// </summary>
    [Required, MaxLength(512)]
    public string Token { get; set; } = string.Empty;

    /// <summary>Lowercase hex SHA-256 hash of the plaintext token, for indexed <c>apiKey</c> lookups.</summary>
    [Required, MaxLength(64)]
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>First few characters of the token for display in account settings metadata.</summary>
    [Required, MaxLength(16)]
    public string TokenPrefix { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; }

    public DateTime? LastUsedAtUtc { get; set; }
}
