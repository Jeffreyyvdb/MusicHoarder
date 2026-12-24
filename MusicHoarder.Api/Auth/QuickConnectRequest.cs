using System.ComponentModel.DataAnnotations;

namespace MusicHoarder.Api.Auth;

public enum QuickConnectStatus
{
    Pending = 0,
    Approved = 1,
    Denied = 2,
    Consumed = 3,
}

/// <summary>
/// Short-lived 6-digit Quick Connect authorization request initiated by a mobile client and
/// approved or denied by a signed-in user in web settings. Only SHA-256 hashes of the 6-digit
/// code and polling secret are persisted.
/// </summary>
public class QuickConnectRequest
{
    [Key]
    public Guid Id { get; set; }

    /// <summary>SHA-256 of the normalized 6-digit code. 32 bytes.</summary>
    [Required]
    public byte[] CodeHash { get; set; } = [];

    /// <summary>SHA-256 of the high-entropy polling secret held by the requesting client. 32 bytes.</summary>
    [Required]
    public byte[] SecretHash { get; set; } = [];

    public QuickConnectStatus Status { get; set; } = QuickConnectStatus.Pending;

    public Guid? ApprovedByUserId { get; set; }

    public User? ApprovedByUser { get; set; }

    public DateTime IssuedAtUtc { get; set; }

    public DateTime ExpiresAtUtc { get; set; }

    public DateTime? ApprovedAtUtc { get; set; }

    public DateTime? ConsumedAtUtc { get; set; }

    [MaxLength(64)]
    public string? RequestedFromIp { get; set; }

    [MaxLength(512)]
    public string? RequestedUserAgent { get; set; }

    public bool IsPending(DateTime nowUtc) =>
        Status == QuickConnectStatus.Pending && ConsumedAtUtc is null && ExpiresAtUtc > nowUtc;

    public bool IsConsumable(DateTime nowUtc) =>
        Status == QuickConnectStatus.Approved
        && ConsumedAtUtc is null
        && ExpiresAtUtc > nowUtc
        && ApprovedByUserId is not null;
}
