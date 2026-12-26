using System.ComponentModel.DataAnnotations;

namespace MusicHoarder.Api.Auth;

public class AuthOptions
{
    public const string SectionName = "Auth";

    /// <summary>
    /// Email of the owner (admin) user. Set via AppHost parameter <c>owner-email</c>. The owner's
    /// row is created at migration time with a placeholder; the seeder updates it from this value
    /// on every boot, so changing your email here propagates without a migration.
    /// </summary>
    [Required, EmailAddress]
    public string OwnerEmail { get; set; } = string.Empty;

    /// <summary>Email of the demo user. Same propagation story as <see cref="OwnerEmail"/>.</summary>
    [Required, EmailAddress]
    public string DemoUserEmail { get; set; } = "demo@musichoarder.local";

    [Range(1, 1440)]
    public int MagicLinkTtlMinutes { get; set; } = 15;

    /// <summary>
    /// How many sign-in emails one account may be sent within <see cref="MagicLinkLimitWindowMinutes"/>.
    /// A request over the limit answers exactly like any other (so it reveals nothing about the
    /// address) but sends nothing and leaves the last link valid. It stops anyone who knows an
    /// address from filling that inbox, and from spending the sender's reputation and quota.
    /// Counted per account in the database, not per IP: every request reaches the API through the
    /// frontend proxy, so the API has no client address it can trust.
    /// </summary>
    [Range(1, 100)]
    public int MagicLinkLimitPerWindow { get; set; } = 5;

    [Range(1, 1440)]
    public int MagicLinkLimitWindowMinutes { get; set; } = 15;

    /// <summary>
    /// Maximum failed password sign-in attempts per normalized email within
    /// <see cref="PasswordLoginLockoutWindowMinutes"/> before subsequent attempts are rejected with
    /// HTTP 429. Tracked per account (not per IP) because traffic arrives through the frontend proxy.
    /// </summary>
    [Range(1, 100)]
    public int PasswordLoginMaxFailedAttempts { get; set; } = 5;

    [Range(1, 1440)]
    public int PasswordLoginLockoutWindowMinutes { get; set; } = 15;

    /// <summary>
    /// Lifetime of a QR pairing token in minutes. Capped at 5 minutes to limit exposure if a QR
    /// code is photographed or left open on screen.
    /// </summary>
    [Range(1, 5)]
    public int PairingTokenTtlMinutes { get; set; } = 5;

    /// <summary>
    /// Lifetime of a 6-digit Quick Connect request in minutes. Capped at 5 minutes.
    /// </summary>
    [Range(1, 5)]
    public int QuickConnectTtlMinutes { get; set; } = 5;

    /// <summary>
    /// Sliding window in minutes for pairing and Quick Connect rate limiting.
    /// </summary>
    [Range(1, 60)]
    public int PairingRateLimitWindowMinutes { get; set; } = 5;

    /// <summary>
    /// Maximum QR pairing token generations per account within <see cref="PairingRateLimitWindowMinutes"/>.
    /// </summary>
    [Range(1, 100)]
    public int PairingCreateLimitPerWindow { get; set; } = 10;

    /// <summary>
    /// Maximum QR pairing token exchange attempts per IP within <see cref="PairingRateLimitWindowMinutes"/>.
    /// Without a reverse proxy that passes the client's address on, everyone shares one address.
    /// </summary>
    [Range(1, 200)]
    public int PairingExchangeLimitPerIpPerWindow { get; set; } = 20;

    /// <summary>
    /// Maximum Quick Connect code generations per IP within <see cref="PairingRateLimitWindowMinutes"/>.
    /// Without a reverse proxy that passes the client's address on, everyone shares one address.
    /// </summary>
    [Range(1, 100)]
    public int QuickConnectInitiateLimitPerIpPerWindow { get; set; } = 10;

    /// <summary>
    /// Maximum poll requests for one Quick Connect code within <see cref="PairingRateLimitWindowMinutes"/>.
    /// The name is from when polls were counted per IP.
    /// </summary>
    [Range(1, 1000)]
    public int QuickConnectPollLimitPerIpPerWindow { get; set; } = 180;

    /// <summary>
    /// Maximum Quick Connect approval/denial attempts per account within
    /// <see cref="PairingRateLimitWindowMinutes"/>.
    /// </summary>
    [Range(1, 100)]
    public int QuickConnectApproveLimitPerWindow { get; set; } = 10;

    /// <summary>
    /// How long a friend-invite link stays redeemable. Much longer than a magic link (the owner
    /// hands it over out-of-band and the recipient may not open it for days), still bounded so a
    /// forgotten link doesn't stay live forever. Default 7 days.
    /// </summary>
    [Range(1, 8760)]
    public int InviteTtlHours { get; set; } = 168;

    [Range(1, 365)]
    public int SessionLifetimeDays { get; set; } = 30;

    /// <summary>
    /// How many demo sessions exist at once. The demo login is anonymous, so nothing else bounds
    /// how many session rows it can write: past this number each new demo session replaces the
    /// oldest one, whose browser is sent back to the login page. Not a rate limit, on purpose:
    /// the API only ever sees the proxy in front of it, so a limit here could not tell one
    /// client from the next, and a shared one would let a single script lock every visitor out.
    /// </summary>
    [Range(1, 100_000)]
    public int DemoSessionLimit { get; set; } = 500;

    [MaxLength(64)]
    public string CookieName { get; set; } = "mh_session";

    /// <summary>
    /// Path containing data-protection keys. Must be writable and persisted across restarts
    /// or every cookie invalidates on reboot. Backed by a docker volume in production.
    /// </summary>
    [Required]
    public string DataProtectionKeysPath { get; set; } = "/data/dpkeys";
}
