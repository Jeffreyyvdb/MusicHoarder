namespace MusicHoarder.Api.Auth;

/// <summary>
/// Default sender when no Resend key is configured. Writes the link to the logs at
/// Information so it's visible in the Aspire dashboard / docker logs. Never used in
/// production once Resend is wired.
/// </summary>
public sealed class ConsoleMagicLinkSender : IMagicLinkSender
{
    private readonly ILogger<ConsoleMagicLinkSender> _logger;

    public ConsoleMagicLinkSender(ILogger<ConsoleMagicLinkSender> logger)
    {
        _logger = logger;
    }

    public bool IsConsoleFallback => true;

    public Task<LinkDelivery> SendAsync(User user, string magicLinkUrl, CancellationToken ct = default)
    {
        // Log the server-generated user id + role rather than the email: the email is
        // user-influenced (log forging, CWE-117) and PII. Id + Role still identifies the
        // account in dev, where only the seeded Owner/Demo users exist.
        var sanitizedUrl = magicLinkUrl
            .Replace("\r", string.Empty)
            .Replace("\n", string.Empty);

        _logger.LogInformation(
            "[MAGIC LINK] for user {UserId} ({Role}): {Url}",
            user.Id, user.Role, sanitizedUrl);
        return Task.FromResult(LinkDelivery.Console);
    }

    public Task<LinkDelivery> SendInviteAsync(User inviter, string inviteeEmail, string inviteUrl, CancellationToken ct = default)
    {
        // Same CWE-117 posture as SendAsync: log the inviter's server-generated id, not emails
        // (the invitee address is owner-typed input), and CRLF-strip the URL.
        var sanitizedUrl = inviteUrl
            .Replace("\r", string.Empty)
            .Replace("\n", string.Empty);

        _logger.LogInformation(
            "[FRIEND INVITE] minted by user {UserId}: {Url}",
            inviter.Id, sanitizedUrl);
        return Task.FromResult(LinkDelivery.Console);
    }

    public Task<LinkDelivery> SendAccountDeletedAsync(Guid userId, string email, CancellationToken ct = default)
    {
        _logger.LogInformation(
            "[ACCOUNT DELETED] user {UserId}: no email service is set up, so tell them yourself", userId);
        return Task.FromResult(LinkDelivery.Console);
    }
}
