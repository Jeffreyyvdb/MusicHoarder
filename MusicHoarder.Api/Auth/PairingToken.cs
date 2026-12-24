using System.ComponentModel.DataAnnotations;

namespace MusicHoarder.Api.Auth;

/// <summary>
/// Short-lived, single-use QR pairing token bound to an active user account and server origin.
/// Only the SHA-256 hash of the raw token is persisted; the raw token is returned once on creation.
/// </summary>
public class PairingToken
{
    [Key]
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public User? User { get; set; }

    /// <summary>SHA-256 of the URL-safe pairing token secret. 32 bytes.</summary>
    [Required]
    public byte[] TokenHash { get; set; } = [];

    /// <summary>Normalized server origin (scheme + host + optional port) this token is bound to.</summary>
    [Required, MaxLength(256)]
    public string Origin { get; set; } = string.Empty;

    public DateTime IssuedAtUtc { get; set; }

    public DateTime ExpiresAtUtc { get; set; }

    public DateTime? ConsumedAtUtc { get; set; }

    [MaxLength(64)]
    public string? RequestedFromIp { get; set; }

    [MaxLength(512)]
    public string? RequestedUserAgent { get; set; }

    public bool IsConsumable(DateTime nowUtc) =>
        ConsumedAtUtc is null && ExpiresAtUtc > nowUtc;
}
