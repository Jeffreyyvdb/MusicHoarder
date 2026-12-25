namespace MusicHoarder.Api.Auth;

public interface IAuthService
{
    /// <summary>
    /// Requests a magic link for the given email. Returns <c>null</c> when the email isn't
    /// a known user (caller maps that to 200 OK anyway to avoid user enumeration). When a
    /// user is found, a fresh token is created, any prior unconsumed tokens for the user
    /// are revoked, and the link is dispatched via <see cref="IMagicLinkSender"/>.
    /// <paramref name="client"/> is <c>"app"</c> when the app shell (mobile/) requested the link:
    /// the emailed URL then lands on the browser handoff page instead of consuming immediately, so
    /// the token stays valid until the app spends it in its own web view (<c>/auth/app</c>).
    /// </summary>
    Task<RequestLinkResult?> RequestLinkAsync(string email, string frontendBaseUrl, string? client, string? ip, string? userAgent, CancellationToken ct);

    /// <summary>
    /// Exchanges a raw token for a new session. Returns <c>null</c> when the token is
    /// invalid, expired, already consumed, or belongs to a disabled user.
    /// </summary>
    Task<Session?> ConsumeLinkAsync(string rawToken, string? ip, string? userAgent, CancellationToken ct);

    /// <summary>Starts a session for the demo user (no link required — exposed publicly).</summary>
    Task<Session?> StartDemoSessionAsync(string? ip, string? userAgent, CancellationToken ct);

    /// <summary>
    /// Loads + refreshes a session if needed. Returns null when not valid. Served from a short-TTL
    /// in-memory cache (bursts of image requests must not hammer Postgres), so revocation/role/
    /// disable paths must call <see cref="InvalidateSession"/> / <see cref="InvalidateUser"/>.
    /// </summary>
    Task<(Session Session, User User)?> ResolveSessionAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Drops the cached resolution of one session (logout/revoke).</summary>
    void InvalidateSession(Guid sessionId);

    /// <summary>Drops the cached resolutions of every session of a user (disable, role or capability change).</summary>
    void InvalidateUser(Guid userId);

    /// <summary>
    /// Loads the given sessions in one query and returns only the live ones (active, user not
    /// disabled), in input order. Read-only: no sliding renewal — used by the account switcher to
    /// validate the active + parked cookie set without a write per parked session.
    /// </summary>
    Task<IReadOnlyList<(Session Session, User User)>> ResolveSessionsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct);

    /// <summary>Revokes one session or all sessions for the user.</summary>
    Task RevokeAsync(Guid sessionId, bool allForUser, CancellationToken ct);

    /// <summary>
    /// Mints (or rotates) the friend invite for the given email. When an active unconsumed invite
    /// already exists for the email, its token is replaced and its expiry reset — the previous
    /// link stops working — because only the hash is stored, so "resend" cannot re-emit the old
    /// URL. Returns <c>null</c> when the email belongs to an existing non-Friend user (the owner
    /// can't invite themselves or the demo). The raw token is only ever available here.
    /// </summary>
    Task<InviteMintResult?> CreateOrRotateInviteAsync(Guid ownerUserId, string email, CancellationToken ct);

    /// <summary>
    /// Resolves a raw invite token without consuming it, so the invite page can render before the
    /// recipient commits (and so an email scanner's GET prefetch can't burn the single use).
    /// Returns <c>null</c> for unknown/expired/revoked/consumed tokens.
    /// </summary>
    Task<InvitePeekResult?> PeekInviteAsync(string rawToken, CancellationToken ct);

    /// <summary>
    /// Consumes an invite: creates the <see cref="UserRole.Member"/> account for the bound email
    /// (or re-enables a previously removed friend with the same email) and starts a session.
    /// Returns <c>null</c> when the token is invalid or the email meanwhile belongs to a
    /// non-Friend user.
    /// </summary>
    Task<Session?> AcceptInviteAsync(string rawToken, string? ip, string? userAgent, CancellationToken ct);

    /// <summary>
    /// Reports whether browser first-run admin setup is required and whether local password login
    /// is enabled on this instance.
    /// </summary>
    Task<SetupStatusResult> GetSetupStatusAsync(CancellationToken ct);

    /// <summary>
    /// Atomically claims the seeded owner account with an email, optional display name, and hashed
    /// password, then starts an authenticated session. Subsequent calls return
    /// <see cref="InitialSetupStatus.AlreadyCompleted"/>.
    /// </summary>
    Task<InitialSetupResult> CompleteInitialSetupAsync(
        string email,
        string? displayName,
        string password,
        string? ip,
        string? userAgent,
        CancellationToken ct);

    /// <summary>
    /// Verifies email and password with constant-time verification and per-account rate limiting,
    /// then starts an authenticated session.
    /// </summary>
    Task<PasswordLoginResult> LoginWithPasswordAsync(
        string email,
        string password,
        string? ip,
        string? userAgent,
        CancellationToken ct);

    /// <summary>
    /// Sets a local password for a passwordless user, or rotates an existing password after
    /// verifying <paramref name="currentPassword"/> under the same PBKDF2 and rate-limit rules
    /// as password sign-in. Optionally revokes all other active sessions for the user.
    /// </summary>
    Task<UpdatePasswordResult> SetPasswordAsync(
        Guid userId,
        string? currentPassword,
        string newPassword,
        bool revokeOtherSessions,
        Guid? currentSessionId,
        CancellationToken ct);

    /// <summary>
    /// Removes the caller's local password after verifying <paramref name="currentPassword"/>, or that
    /// <paramref name="currentSessionId"/> signed in within the last 15 minutes, refusing if the user has no registered passkey and the server has no configured email delivery fallback.
    /// </summary>
    Task<RemovePasswordResult> RemovePasswordAsync(Guid userId, string? currentPassword, Guid? currentSessionId, CancellationToken ct);

    /// <summary>
    /// Creates a short-lived (at most 5 minutes), single-use QR pairing token bound to
    /// <paramref name="userId"/> and normalized <paramref name="origin"/>. Revokes any prior
    /// unconsumed pairing tokens for the user and stores only the SHA-256 hash of the token.
    /// </summary>
    Task<PairingTokenCreateResult> CreatePairingTokenAsync(
        Guid userId,
        string origin,
        string? ip,
        string? userAgent,
        CancellationToken ct);

    /// <summary>
    /// Atomically exchanges a raw QR pairing token for a new session. Validates the hashed token,
    /// expiry, active user status, and optional <paramref name="expectedOrigin"/>, then marks the
    /// token consumed so replays are rejected.
    /// </summary>
    Task<PairingExchangeResult> ExchangePairingTokenAsync(
        string rawToken,
        string? expectedOrigin,
        string? ip,
        string? userAgent,
        CancellationToken ct);

    /// <summary>
    /// Initiates a 6-digit Quick Connect authorization request for a mobile client. Stores only
    /// SHA-256 hashes of the code and polling secret and enforces per-IP rate limiting.
    /// </summary>
    Task<QuickConnectInitiateResult> InitiateQuickConnectAsync(
        string? ip,
        string? userAgent,
        CancellationToken ct);

    /// <summary>
    /// Approves or denies a pending 6-digit Quick Connect request on behalf of a signed-in user.
    /// Enforces both per-account and per-IP rate limiting.
    /// </summary>
    Task<QuickConnectDecisionResult> RespondQuickConnectAsync(
        Guid userId,
        string code,
        bool approve,
        string? ip,
        CancellationToken ct);

    /// <summary>
    /// Polls a Quick Connect request by its client-held secret. When approved, atomically marks
    /// the request consumed and creates a new session for the approving user.
    /// </summary>
    Task<QuickConnectPollResult> PollQuickConnectAsync(
        string secret,
        string? ip,
        string? userAgent,
        CancellationToken ct);
}

public sealed record RequestLinkResult(string? DevMagicLinkUrl);

/// <summary>The freshly minted invite plus its raw token (shown once, never stored).</summary>
public sealed record InviteMintResult(Invite Invite, string RawToken);

public sealed record InvitePeekResult(string InviterName, string Email);

public sealed record SetupStatusResult(bool SetupRequired, bool PasswordLoginEnabled);

public enum InitialSetupStatus
{
    Succeeded,
    AlreadyCompleted,
    InvalidEmail,
    EmailInUse,
    DisplayNameTooLong,
    PasswordTooShort,
    PasswordTooLong,
}

public sealed record InitialSetupResult(InitialSetupStatus Status, Session? Session = null);

public enum PasswordLoginStatus
{
    Succeeded,
    InvalidCredentials,
    RateLimited,
}

public sealed record PasswordLoginResult(
    PasswordLoginStatus Status,
    Session? Session = null,
    int? RetryAfterSeconds = null);

public enum UpdatePasswordStatus
{
    Succeeded,
    CurrentPasswordRequired,
    InvalidCurrentPassword,
    RateLimited,
    PasswordTooShort,
    PasswordTooLong,
    UserUnavailable,
}

public sealed record UpdatePasswordResult(
    UpdatePasswordStatus Status,
    int RevokedOtherSessions = 0,
    int? RetryAfterSeconds = null);

public enum RemovePasswordStatus
{
    Succeeded,
    NoFallbackMethod,
    CurrentPasswordRequired,
    InvalidCurrentPassword,
    RateLimited,
    UserUnavailable,
}

public sealed record RemovePasswordResult(RemovePasswordStatus Status, int? RetryAfterSeconds = null);

public enum PairingTokenCreateStatus
{
    Succeeded,
    InvalidOrigin,
    RateLimited,
    UserUnavailable,
}

public sealed record PairingTokenCreateResult(
    PairingTokenCreateStatus Status,
    string? RawToken = null,
    string? Origin = null,
    DateTime? ExpiresAtUtc = null,
    int? TtlSeconds = null,
    int? RetryAfterSeconds = null);

public enum PairingExchangeStatus
{
    Succeeded,
    InvalidOrExpired,
    RateLimited,
}

public sealed record PairingExchangeResult(
    PairingExchangeStatus Status,
    Session? Session = null,
    int? RetryAfterSeconds = null);

public enum QuickConnectInitiateStatus
{
    Succeeded,
    RateLimited,
}

public sealed record QuickConnectInitiateResult(
    QuickConnectInitiateStatus Status,
    string? Code = null,
    string? Secret = null,
    DateTime? ExpiresAtUtc = null,
    int? TtlSeconds = null,
    int? RetryAfterSeconds = null);

public enum QuickConnectDecisionStatus
{
    Approved,
    Denied,
    InvalidOrExpired,
    RateLimited,
    UserUnavailable,
}

public sealed record QuickConnectDecisionResult(
    QuickConnectDecisionStatus Status,
    int? RetryAfterSeconds = null);

public enum QuickConnectPollStatus
{
    Pending,
    Approved,
    Denied,
    InvalidOrExpired,
    RateLimited,
}

public sealed record QuickConnectPollResult(
    QuickConnectPollStatus Status,
    Session? Session = null,
    DateTime? ExpiresAtUtc = null,
    int? RetryAfterSeconds = null);
