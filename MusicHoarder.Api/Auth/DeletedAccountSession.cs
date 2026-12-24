using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;

namespace MusicHoarder.Api.Auth;

/// <summary>
/// A session that ended because its account was deleted. It lets a device that still holds that session's
/// cookie learn that the account is gone, which an ordinary 401 does not say, so that it can remove the music
/// it kept for the account. Nothing personal is in it: the session id only as a hash, and the id of an
/// emptied account.
/// </summary>
public class DeletedAccountSession
{
    [MaxLength(32)]
    public byte[] SessionHash { get; set; } = [];

    public Guid UserId { get; set; }

    /// <summary>When the session would have ended by itself. No cookie outlives it, so the row can go then.</summary>
    public DateTime ExpiresAtUtc { get; set; }

    public static byte[] HashOf(Guid sessionId) => SHA256.HashData(sessionId.ToByteArray());
}
