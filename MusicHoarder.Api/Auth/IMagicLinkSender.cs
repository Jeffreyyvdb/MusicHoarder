namespace MusicHoarder.Api.Auth;

public enum LinkDelivery { Console, Email }

public interface IMagicLinkSender
{
    /// <summary>
    /// Delivers the magic link to the user via whatever channel the implementation supports.
    /// Throws on permanent failure; the request endpoint surfaces that as a 503 so the client
    /// knows the email didn't go out.
    /// </summary>
    Task<LinkDelivery> SendAsync(User user, string magicLinkUrl, CancellationToken ct = default);

    /// <summary>
    /// Delivers a friend-invite link to an address that has no account yet (so it takes the raw
    /// email, not a <see cref="User"/>). Same failure contract as
    /// <see cref="SendAsync(User, string, CancellationToken)"/>: throws on permanent failure and
    /// the endpoint surfaces a 503.
    /// </summary>
    Task<LinkDelivery> SendInviteAsync(User inviter, string inviteeEmail, string inviteUrl, CancellationToken ct = default);

    /// <summary>
    /// Tells a person that their account has been deleted. It takes the raw address, which the account no
    /// longer has. Throws on failure; the deletion stands either way.
    /// </summary>
    Task<LinkDelivery> SendAccountDeletedAsync(Guid userId, string email, CancellationToken ct = default);

    /// <summary>
    /// True when this sender is the no-email-fallback (links written to the logs). Drives the
    /// startup banner announcing that mode, the <c>magicLinkInLogs</c> flag on the
    /// /api/auth/request-link response (config-level, so enumeration-safe),
    /// <c>emailDeliveryConfigured</c> on /api/auth/me, and refusing to remove the last password
    /// or passkey when there is no email.
    /// </summary>
    bool IsConsoleFallback { get; }
}
