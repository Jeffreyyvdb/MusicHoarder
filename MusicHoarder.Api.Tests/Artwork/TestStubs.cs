using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Auth;

namespace MusicHoarder.Api.Tests.Artwork;

/// <summary>A no-op <see cref="ICoverThumbnailService"/> for tests that only need the type.</summary>
internal sealed class StubCoverThumbnailService : ICoverThumbnailService
{
    public string CacheDirectory => "/cache";
    public Task<string?> GetCachedPathAsync(string identityPath, long identityStamp, int requestedSize, CancellationToken ct = default) => Task.FromResult<string?>(null);
    public Task<ResolvedCover?> GetThumbnailAsync(ResolvedCover source, string identityPath, int size, CancellationToken ct = default)
        => Task.FromResult<ResolvedCover?>(null);
    public void Prewarm(ResolvedCover source, string identityPath) { }

    public Task<ResolvedCover?> TryGetCachedThumbnailAsync(string identityPath, int size, CancellationToken ct = default) => Task.FromResult<ResolvedCover?>(null);
}

/// <summary>
/// An <see cref="IAuthService"/> that supports nothing — for endpoint tests whose path never
/// touches auth beyond the invalidation calls, which it records so a test can assert that a change
/// to an account drops its cached session resolution.
/// </summary>
internal class NoOpAuthService : IAuthService
{
    public Task<RequestLinkResult?> RequestLinkAsync(string email, string frontendBaseUrl, string? client, string? ip, string? userAgent, CancellationToken ct)
        => Task.FromResult<RequestLinkResult?>(null);

    public Task<Session?> ConsumeLinkAsync(string rawToken, string? ip, string? userAgent, CancellationToken ct)
        => Task.FromResult<Session?>(null);

    public Task<Session?> StartDemoSessionAsync(string? ip, string? userAgent, CancellationToken ct)
        => Task.FromResult<Session?>(null);

    public virtual Task<(Session Session, User User)?> ResolveSessionAsync(Guid sessionId, CancellationToken ct)
        => Task.FromResult<(Session, User)?>(null);

    public virtual Task<IReadOnlyList<(Session Session, User User)>> ResolveSessionsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<(Session, User)>>([]);

    public Task RevokeAsync(Guid sessionId, bool allForUser, CancellationToken ct) => Task.CompletedTask;

    public List<Guid> InvalidatedSessions { get; } = [];

    public List<Guid> InvalidatedUsers { get; } = [];

    public void InvalidateSession(Guid sessionId) => InvalidatedSessions.Add(sessionId);

    public void InvalidateUser(Guid userId) => InvalidatedUsers.Add(userId);

    public virtual Task<InviteMintResult?> CreateOrRotateInviteAsync(Guid ownerUserId, string email, CancellationToken ct)
        => Task.FromResult<InviteMintResult?>(null);

    public Task<InvitePeekResult?> PeekInviteAsync(string rawToken, CancellationToken ct)
        => Task.FromResult<InvitePeekResult?>(null);

    public Task<Session?> AcceptInviteAsync(string rawToken, string? ip, string? userAgent, CancellationToken ct)
        => Task.FromResult<Session?>(null);

    public Task<SetupStatusResult> GetSetupStatusAsync(CancellationToken ct)
        => Task.FromResult(new SetupStatusResult(false, false));

    public Task<InitialSetupResult> CompleteInitialSetupAsync(string email, string? displayName, string password, string? ip, string? userAgent, CancellationToken ct)
        => Task.FromResult(new InitialSetupResult(InitialSetupStatus.AlreadyCompleted));

    public Task<PasswordLoginResult> LoginWithPasswordAsync(string email, string password, string? ip, string? userAgent, CancellationToken ct)
        => Task.FromResult(new PasswordLoginResult(PasswordLoginStatus.InvalidCredentials));

    public virtual Task<UpdatePasswordResult> SetPasswordAsync(Guid userId, string? currentPassword, string newPassword, bool revokeOtherSessions, Guid? currentSessionId, CancellationToken ct)
        => Task.FromResult(new UpdatePasswordResult(UpdatePasswordStatus.UserUnavailable));

    public virtual Task<RemovePasswordResult> RemovePasswordAsync(Guid userId, string? currentPassword, Guid? currentSessionId, CancellationToken ct)
        => Task.FromResult(new RemovePasswordResult(RemovePasswordStatus.UserUnavailable));

    public Task<PairingTokenCreateResult> CreatePairingTokenAsync(Guid userId, string origin, string? ip, string? userAgent, CancellationToken ct)
        => Task.FromResult(new PairingTokenCreateResult(PairingTokenCreateStatus.UserUnavailable));

    public Task<PairingExchangeResult> ExchangePairingTokenAsync(string rawToken, string? expectedOrigin, string? ip, string? userAgent, CancellationToken ct)
        => Task.FromResult(new PairingExchangeResult(PairingExchangeStatus.InvalidOrExpired));

    public Task<QuickConnectInitiateResult> InitiateQuickConnectAsync(string? ip, string? userAgent, CancellationToken ct)
        => Task.FromResult(new QuickConnectInitiateResult(QuickConnectInitiateStatus.RateLimited));

    public Task<QuickConnectDecisionResult> RespondQuickConnectAsync(Guid userId, string code, bool approve, CancellationToken ct)
        => Task.FromResult(new QuickConnectDecisionResult(QuickConnectDecisionStatus.InvalidOrExpired));

    public Task<QuickConnectPollResult> PollQuickConnectAsync(string secret, string? ip, string? userAgent, CancellationToken ct)
        => Task.FromResult(new QuickConnectPollResult(QuickConnectPollStatus.InvalidOrExpired));
}

/// <summary>Stands in for the TagLib reader: every file carries <paramref name="picture"/>, or none.</summary>
internal sealed class FixedEmbeddedPictureReader(EmbeddedPicture? picture = null) : IEmbeddedPictureReader
{
    public EmbeddedPicture? ReadFront(string filePath) => picture;
}
