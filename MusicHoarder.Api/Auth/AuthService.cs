using System.Buffers.Text;
using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Auth;

public sealed class AuthService : IAuthService
{
    private static readonly TimeSpan SlidingExtensionThreshold = TimeSpan.FromDays(7);

    /// <summary>
    /// How long a resolved session is served from memory before it is re-read from Postgres. A
    /// burst of cover/portrait requests during a scroll would otherwise run one Sessions+Users
    /// query per image. Revocation and account changes invalidate explicitly, so this TTL only
    /// bounds the residual lag of anything that changes a row without going through
    /// <see cref="InvalidateSession"/>/<see cref="InvalidateUser"/>.
    /// </summary>
    private static readonly TimeSpan SessionCacheTtl = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<Guid, (Session Session, User User, DateTime CachedAtUtc)> _sessionCache = new();

    private const int DemoTrimBatch = 500;
    private readonly SemaphoreSlim _demoLoginLock = new(1, 1);

    internal const int MinimumPasswordLength = 12;
    internal const int MaximumPasswordLength = 1024;
    private const int MaxTrackedAttemptBuckets = 1024;
    private const int MaximumEmailLength = 256;

    private static readonly EmailAddressAttribute EmailValidator = new();
    private static readonly PasswordHasher<User> PasswordHasher = new();
    private static readonly User DummyPasswordUser = new()
    {
        Id = Guid.Empty,
        Email = "dummy@invalid.local",
        EmailNormalized = "DUMMY@INVALID.LOCAL",
    };
    private static readonly string DummyPasswordHash =
        PasswordHasher.HashPassword(DummyPasswordUser, "constant-time-dummy-password-padding");

    private readonly SemaphoreSlim _setupLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, PasswordAttemptBucket> _accountPasswordAttempts = new();
    private readonly ConcurrentDictionary<string, PasswordAttemptBucket> _passwordAttempts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PasswordAttemptBucket> _pairingRateLimits = new(StringComparer.Ordinal);

    // Bumped by every invalidation. A resolution only goes into the cache when no invalidation
    // happened while it was reading: otherwise a read that saw the session just before a revoke
    // could put it back right after the revoke cleared it.
    private long _invalidationGeneration;

    // Expired entries are swept at most once per TTL, so sessions that are never seen again (a
    // demo visitor, a closed tab) do not stay in memory until a restart.
    private long _lastSweepTicks;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IMagicLinkSender _sender;
    private readonly IHostEnvironment _hostEnv;
    private readonly IOptionsMonitor<AuthOptions> _options;
    private readonly ILogger<AuthService> _logger;

    public AuthService(
        IServiceScopeFactory scopeFactory,
        IMagicLinkSender sender,
        IHostEnvironment hostEnv,
        IOptionsMonitor<AuthOptions> options,
        ILogger<AuthService> logger)
    {
        _scopeFactory = scopeFactory;
        _sender = sender;
        _hostEnv = hostEnv;
        _options = options;
        _logger = logger;
    }

    public async Task<RequestLinkResult?> RequestLinkAsync(
        string email,
        string frontendBaseUrl,
        string? client,
        string? ip,
        string? userAgent,
        CancellationToken ct)
    {
        var normalized = User.Normalize(email);
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var user = await db.Users
            .FirstOrDefaultAsync(u => u.EmailNormalized == normalized && !u.IsDisabled, ct)
            .ConfigureAwait(false);
        if (user is null)
        {
            _logger.LogInformation("Magic-link requested for unknown/disabled email (suppressed).");
            return null;
        }

        var nowUtc = DateTime.UtcNow;
        var options = _options.CurrentValue;
        var windowStartUtc = nowUtc.AddMinutes(-options.MagicLinkLimitWindowMinutes);
        var sentInWindow = await db.MagicLinkTokens
            .CountAsync(t => t.UserId == user.Id && t.IssuedAtUtc > windowStartUtc, ct)
            .ConfigureAwait(false);
        if (sentInWindow >= options.MagicLinkLimitPerWindow)
        {
            // Same answer as an unknown address, and the last link sent stays valid.
            _logger.LogWarning(
                "Magic-link request over the limit for user {UserId} ({Count} in {Minutes} min); nothing sent.",
                user.Id, sentInWindow, options.MagicLinkLimitWindowMinutes);
            return null;
        }

        // Revoke any prior unconsumed tokens for this user.
        var prior = await db.MagicLinkTokens
            .Where(t => t.UserId == user.Id && t.ConsumedAtUtc == null && t.ExpiresAtUtc > nowUtc)
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var t in prior)
            t.ConsumedAtUtc = nowUtc; // mark consumed so they can't be used; not a real consume.

        var rawToken = GenerateRawToken();
        var token = new MagicLinkToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = Sha256(rawToken),
            IssuedAtUtc = nowUtc,
            ExpiresAtUtc = nowUtc.AddMinutes(options.MagicLinkTtlMinutes),
            RequestedFromIp = ip,
            RequestedUserAgent = ClampUserAgent(userAgent),
        };
        db.MagicLinkTokens.Add(token);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var callbackUrl = BuildCallbackUrl(
            frontendBaseUrl,
            rawToken,
            forApp: string.Equals(client, "app", StringComparison.OrdinalIgnoreCase));

        LinkDelivery delivery;
        try
        {
            delivery = await _sender.SendAsync(user, callbackUrl, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Not rethrown: only a known address gets this far, so an error would tell which ones have an account.
            _logger.LogError(ex, "Failed to send magic link for {Email}", user.Email);
            return null;
        }

        // In Development, return the dev URL so devs can click without checking email.
        var devUrl = _hostEnv.IsDevelopment() && delivery == LinkDelivery.Console ? callbackUrl : null;
        return new RequestLinkResult(devUrl);
    }

    public async Task<Session?> ConsumeLinkAsync(
        string rawToken,
        string? ip,
        string? userAgent,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawToken)) return null;

        var hash = Sha256(rawToken);
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var nowUtc = DateTime.UtcNow;

        var token = await db.MagicLinkTokens
            .Include(t => t.User)
            .FirstOrDefaultAsync(t => t.TokenHash == hash, ct)
            .ConfigureAwait(false);

        if (token is null || !token.IsConsumable(nowUtc) || token.User is null || token.User.IsDisabled)
            return null;

        token.ConsumedAtUtc = nowUtc;
        token.User.LastLoginAtUtc = nowUtc;
        var session = CreateSession(token.UserId, ip, userAgent, nowUtc);
        db.Sessions.Add(session);

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            return null;
        }
        return session;
    }

    public async Task<Session?> StartDemoSessionAsync(string? ip, string? userAgent, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var nowUtc = DateTime.UtcNow;

        var demo = await db.Users
            .FirstOrDefaultAsync(u => u.Id == WellKnownUsers.DemoId && !u.IsDisabled, ct)
            .ConfigureAwait(false);
        if (demo is null) return null;

        demo.LastLoginAtUtc = nowUtc;
        var session = CreateSession(demo.Id, ip, userAgent, nowUtc);
        db.Sessions.Add(session);

        // One demo login at a time, insert and trim together: a second login trimming between this
        // one's insert and its own trim would otherwise remove the session about to be returned.
        await _demoLoginLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            try
            {
                // Not the request's token: the session is saved, so a caller that hangs up here
                // must not leave the trim undone.
                await TrimDemoSessionsAsync(db, session.Id, nowUtc, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The sign-in itself succeeded; the next demo login trims again.
                _logger.LogWarning(ex, "Trimming demo sessions failed.");
            }
        }
        finally
        {
            _demoLoginLock.Release();
        }
        return session;
    }

    /// <summary>
    /// Bounds the demo account's session rows: ended ones go, and so does every live one past the
    /// newest <see cref="AuthOptions.DemoSessionLimit"/>. Anyone can start a demo session without
    /// signing in, so without this the table grows for as long as someone keeps asking. It removes
    /// at most <see cref="DemoTrimBatch"/> rows of each kind, so a backlog is worked off over
    /// several logins instead of holding one up.
    /// </summary>
    private async Task TrimDemoSessionsAsync(MusicHoarderDbContext db, Guid keepId, DateTime nowUtc, CancellationToken ct)
    {
        var limit = Math.Max(1, _options.CurrentValue.DemoSessionLimit);
        var demoSessions = db.Sessions.Where(s => s.UserId == WellKnownUsers.DemoId);

        var ended = await demoSessions
            .Where(s => s.RevokedAtUtc != null || s.ExpiresAtUtc <= nowUtc)
            .OrderBy(s => s.IssuedAtUtc).ThenBy(s => s.Id)
            .Take(DemoTrimBatch)
            .ToListAsync(ct).ConfigureAwait(false);
        // Every live session but the new one, which always stays: oldest first, so a backlog
        // larger than one batch loses its oldest sessions and not its most recent ones.
        var others = demoSessions.Where(s => s.RevokedAtUtc == null && s.ExpiresAtUtc > nowUtc && s.Id != keepId);
        var excess = await others.CountAsync(ct).ConfigureAwait(false) - (limit - 1);
        var overLimit = excess <= 0
            ? []
            : await others
                .OrderBy(s => s.IssuedAtUtc).ThenBy(s => s.Id)
                .Take(Math.Min(excess, DemoTrimBatch))
                .ToListAsync(ct).ConfigureAwait(false);
        if (ended.Count + overLimit.Count == 0) return;

        db.Sessions.RemoveRange(ended);
        db.Sessions.RemoveRange(overLimit);
        await db.SaveSkippingVanishedRowsAsync(ct).ConfigureAwait(false);

        // A dropped session must stop working on its next request, not after the cache TTL.
        foreach (var session in overLimit) InvalidateSession(session.Id);
    }

    public async Task<(Session Session, User User)?> ResolveSessionAsync(Guid sessionId, CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        if (_sessionCache.TryGetValue(sessionId, out var cached) && nowUtc - cached.CachedAtUtc < SessionCacheTtl)
            return (cached.Session, cached.User);

        var generation = Interlocked.Read(ref _invalidationGeneration);
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var session = await db.Sessions
            .Include(s => s.User)
            .FirstOrDefaultAsync(s => s.Id == sessionId, ct)
            .ConfigureAwait(false);

        if (session is null || session.User is null || session.User.IsDisabled)
        {
            _sessionCache.TryRemove(sessionId, out _);
            return null;
        }
        if (!session.IsActive(nowUtc))
        {
            _sessionCache.TryRemove(sessionId, out _);
            return null;
        }

        // Sliding lifetime: only write when the remaining lifetime is below the threshold to avoid
        // a write per request.
        var remaining = session.ExpiresAtUtc - nowUtc;
        if (remaining < SlidingExtensionThreshold)
        {
            session.ExpiresAtUtc = nowUtc.AddDays(_options.CurrentValue.SessionLifetimeDays);
            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            catch (DbUpdateConcurrencyException)
            {
                // The row went while this request held it (a demo session trimmed past the limit).
                _sessionCache.TryRemove(sessionId, out _);
                return null;
            }
        }

        // The entities outlive the scope that loaded them; nothing mutates them after this point
        // (the sliding write above happened before caching).
        if (Interlocked.Read(ref _invalidationGeneration) == generation)
        {
            _sessionCache[sessionId] = (session, session.User, nowUtc);
            // An invalidation that raced the store above wins: drop what was just stored.
            if (Interlocked.Read(ref _invalidationGeneration) != generation)
                _sessionCache.TryRemove(sessionId, out _);
        }
        SweepExpiredSessions(nowUtc);
        return (session, session.User);
    }

    private void SweepExpiredSessions(DateTime nowUtc)
    {
        var last = Interlocked.Read(ref _lastSweepTicks);
        if (nowUtc.Ticks - last < SessionCacheTtl.Ticks
            || Interlocked.CompareExchange(ref _lastSweepTicks, nowUtc.Ticks, last) != last)
            return;

        foreach (var pair in _sessionCache)
        {
            if (nowUtc - pair.Value.CachedAtUtc >= SessionCacheTtl)
                _sessionCache.TryRemove(pair);
        }
    }

    public void InvalidateSession(Guid sessionId)
    {
        Interlocked.Increment(ref _invalidationGeneration);
        _sessionCache.TryRemove(sessionId, out _);
    }

    public void InvalidateUser(Guid userId)
    {
        Interlocked.Increment(ref _invalidationGeneration);
        foreach (var pair in _sessionCache)
        {
            if (pair.Value.User.Id == userId)
                _sessionCache.TryRemove(pair.Key, out _);
        }
    }

    public async Task<IReadOnlyList<(Session Session, User User)>> ResolveSessionsAsync(
        IReadOnlyCollection<Guid> sessionIds,
        CancellationToken ct)
    {
        if (sessionIds.Count == 0) return [];

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var nowUtc = DateTime.UtcNow;

        var sessions = await db.Sessions.AsNoTracking()
            .Include(s => s.User)
            .Where(s => sessionIds.Contains(s.Id))
            .ToListAsync(ct).ConfigureAwait(false);

        var byId = sessions
            .Where(s => s.User is not null && !s.User.IsDisabled && s.IsActive(nowUtc))
            .ToDictionary(s => s.Id);

        var result = new List<(Session, User)>(byId.Count);
        foreach (var id in sessionIds)
        {
            if (byId.TryGetValue(id, out var s))
                result.Add((s, s.User!));
        }
        return result;
    }

    public async Task RevokeAsync(Guid sessionId, bool allForUser, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var nowUtc = DateTime.UtcNow;

        var session = await db.Sessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct).ConfigureAwait(false);
        if (session is null) return;

        var revokeAll = allForUser && session.UserId != WellKnownUsers.DemoId;
        if (revokeAll)
        {
            await EndOpenPairingsAsync(db, session.UserId, nowUtc, ct).ConfigureAwait(false);
            var all = await db.Sessions
                .Where(s => s.UserId == session.UserId && s.RevokedAtUtc == null)
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (var s in all) s.RevokedAtUtc = nowUtc;

            // Push subscriptions and app device tokens are keyed by account, not session; drop
            // them so signed-out browsers and phones stop receiving notification previews.
            await RemovePushRegistrationsAsync(db, session.UserId, createdBeforeUtc: null, ct).ConfigureAwait(false);
        }
        else
        {
            session.RevokedAtUtc = nowUtc;
        }
        // A row that went while this request held it (a demo session trimmed past the limit) is
        // ended just as well, and must not undo the other rows of this save.
        await db.SaveSkippingVanishedRowsAsync(ct).ConfigureAwait(false);
        var revokedUtc = DateTime.UtcNow;

        // A revoked session must stop working on its very next request, not after the cache TTL.
        InvalidateSession(sessionId);
        if (!revokeAll) return;
        InvalidateUser(session.UserId);

        // Once more, now the revocation is committed: a registration that saved after the read
        // above, but checked its session before this commit, is found here. One that saves after
        // this read finds its session revoked and takes its own row back (PushEndpoints), so
        // between the three no registration outlives this. Only rows made before the commit: one
        // made since is a new sign-in's, or a late one that takes itself back.
        await DropPushRegistrationsAsync(db, session.UserId, revokedUtc).ConfigureAwait(false);
    }

    internal static async Task DropPushRegistrationsAsync(
        MusicHoarderDbContext db, Guid userId, DateTime revokedUtc)
    {
        // Revocation has committed: a client that goes away must not leave push registrations behind.
        await RemovePushRegistrationsAsync(db, userId, revokedUtc, CancellationToken.None).ConfigureAwait(false);
        await db.SaveSkippingVanishedRowsAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task RemovePushRegistrationsAsync(
        MusicHoarderDbContext db, Guid userId, DateTime? createdBeforeUtc, CancellationToken ct)
    {
        var cutoff = createdBeforeUtc ?? DateTime.MaxValue;
        db.WebPushSubscriptions.RemoveRange(await db.WebPushSubscriptions.IgnoreQueryFilters()
            .Where(p => p.UserId == userId && p.CreatedAtUtc < cutoff)
            .ToListAsync(ct).ConfigureAwait(false));
        db.ApnsDevices.RemoveRange(await db.ApnsDevices.IgnoreQueryFilters()
            .Where(d => d.UserId == userId && d.CreatedAtUtc < cutoff)
            .ToListAsync(ct).ConfigureAwait(false));
    }

    public async Task<InviteMintResult?> CreateOrRotateInviteAsync(Guid ownerUserId, string email, CancellationToken ct)
    {
        var normalized = User.Normalize(email);
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var nowUtc = DateTime.UtcNow;

        // The email must not belong to an existing non-Friend account: the owner can't invite
        // themselves or the demo. A disabled Friend is fine — acceptance re-enables them.
        var existingUser = await db.Users
            .FirstOrDefaultAsync(u => u.EmailNormalized == normalized, ct)
            .ConfigureAwait(false);
        if (existingUser is not null && existingUser.Role != UserRole.Member)
            return null;

        var rawToken = GenerateRawToken();

        // Explicit CreatedByUserId predicate (not just the ambient query filter): this method
        // may run in a background scope where the filter is off.
        var invite = await db.Invites.IgnoreQueryFilters()
            .Where(i => i.CreatedByUserId == ownerUserId
                && i.EmailNormalized == normalized
                && i.ConsumedAtUtc == null
                && i.RevokedAtUtc == null
                && i.ExpiresAtUtc > nowUtc)
            .OrderByDescending(i => i.CreatedAtUtc)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (invite is null)
        {
            invite = new Invite
            {
                Id = Guid.NewGuid(),
                CreatedByUserId = ownerUserId,
                Email = email.Trim(),
                EmailNormalized = normalized,
                CreatedAtUtc = nowUtc,
            };
            db.Invites.Add(invite);
        }

        // Rotate-in-place for an existing active invite: the old link dies, the row (and the
        // owner's mental model of "one pending invite per person") stays.
        invite.TokenHash = Sha256(rawToken);
        invite.CreatedAtUtc = nowUtc;
        invite.ExpiresAtUtc = nowUtc.AddHours(_options.CurrentValue.InviteTtlHours);

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new InviteMintResult(invite, rawToken);
    }

    public async Task<InvitePeekResult?> PeekInviteAsync(string rawToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawToken)) return null;

        var hash = Sha256(rawToken);
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var nowUtc = DateTime.UtcNow;

        // IgnoreQueryFilters: the clicker is anonymous — or worse, carries a stale demo/friend
        // cookie whose Invites filter (CreatedByUserId == theirs) would hide the row.
        var invite = await db.Invites.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(i => i.TokenHash == hash, ct)
            .ConfigureAwait(false);
        if (invite is null || !invite.IsConsumable(nowUtc)) return null;

        var inviter = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == invite.CreatedByUserId, ct)
            .ConfigureAwait(false);

        if (inviter is not { Role: UserRole.Admin, IsDisabled: false }) return null;

        return new InvitePeekResult(inviter.DisplayName ?? "The owner", invite.Email);
    }

    public async Task<Session?> AcceptInviteAsync(string rawToken, string? ip, string? userAgent, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawToken)) return null;
        var hash = Sha256(rawToken);

        // Two attempts: if a concurrent accept for the same email wins the unique-EmailNormalized
        // race, the retry (in a fresh scope, so no poisoned change tracker) finds the existing
        // user and proceeds down the reuse path. The invite's ConsumedAtUtc guards double-consume.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var nowUtc = DateTime.UtcNow;

            var invite = await db.Invites.IgnoreQueryFilters()
                .FirstOrDefaultAsync(i => i.TokenHash == hash, ct)
                .ConfigureAwait(false);
            if (invite is null || !invite.IsConsumable(nowUtc)) return null;

            var inviter = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == invite.CreatedByUserId, ct)
                .ConfigureAwait(false);
            if (inviter is not { Role: UserRole.Admin, IsDisabled: false }) return null;

            var user = await db.Users
                .FirstOrDefaultAsync(u => u.EmailNormalized == invite.EmailNormalized, ct)
                .ConfigureAwait(false);

            if (user is null)
            {
                user = new User
                {
                    Id = Guid.NewGuid(),
                    Email = invite.Email,
                    EmailNormalized = invite.EmailNormalized,
                    Role = UserRole.Member,
                    Capabilities = CapabilityDefaults.NewMember,
                    CreatedAtUtc = nowUtc,
                };
                db.Users.Add(user);
            }
            else if (user.Role == UserRole.Member)
            {
                // Admin-authorized re-entry: a removed ("disabled") member accepting a fresh
                // invite comes back, instead of dead-ending at a disabled account. Capabilities
                // are deliberately left as they were — re-inviting someone must not silently
                // restore a capability the admin revoked.
                user.IsDisabled = false;
            }
            else
            {
                // The email meanwhile belongs to the admin/demo (CreateOrRotate already rejects
                // this; here we guard the race). Uniform failure.
                return null;
            }

            invite.ConsumedAtUtc = nowUtc;
            invite.ConsumedByUserId = user.Id;
            user.LastLoginAtUtc = nowUtc;
            var session = CreateSession(user.Id, ip, userAgent, nowUtc);
            db.Sessions.Add(session);

            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                return session;
            }
            catch (DbUpdateConcurrencyException)
            {
                return null;
            }
            catch (DbUpdateException) when (attempt == 0)
            {
                _logger.LogInformation("Invite accept hit a concurrent user insert; retrying once.");
            }
        }
        return null;
    }

    public async Task<SetupStatusResult> GetSetupStatusAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var owner = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == WellKnownUsers.OwnerId, ct)
            .ConfigureAwait(false);
        var setupRequired = await IsSetupRequiredAsync(db, owner, ct).ConfigureAwait(false);
        var passwordLoginEnabled = await db.Users.AsNoTracking()
            .AnyAsync(u => !u.IsDisabled && u.PasswordHash != null && u.PasswordHash != "", ct)
            .ConfigureAwait(false);

        return new SetupStatusResult(setupRequired, passwordLoginEnabled);
    }

    public async Task<InitialSetupResult> CompleteInitialSetupAsync(
        string email,
        string? displayName,
        string password,
        string? ip,
        string? userAgent,
        CancellationToken ct)
    {
        await _setupLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

            var owner = await db.Users
                .FirstOrDefaultAsync(u => u.Id == WellKnownUsers.OwnerId, ct)
                .ConfigureAwait(false);
            if (!await IsSetupRequiredAsync(db, owner, ct).ConfigureAwait(false))
                return new InitialSetupResult(InitialSetupStatus.AlreadyCompleted);

            var trimmedEmail = email?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(trimmedEmail)
                || trimmedEmail.Length > MaximumEmailLength
                || !EmailValidator.IsValid(trimmedEmail))
                return new InitialSetupResult(InitialSetupStatus.InvalidEmail);

            var trimmedDisplayName = displayName?.Trim();
            if (string.IsNullOrEmpty(trimmedDisplayName))
                trimmedDisplayName = null;
            if (trimmedDisplayName is { Length: > 100 })
                return new InitialSetupResult(InitialSetupStatus.DisplayNameTooLong);

            if (string.IsNullOrEmpty(password) || password.Length < MinimumPasswordLength)
                return new InitialSetupResult(InitialSetupStatus.PasswordTooShort);
            if (password.Length > MaximumPasswordLength)
                return new InitialSetupResult(InitialSetupStatus.PasswordTooLong);

            var normalized = User.Normalize(trimmedEmail);
            var emailInUse = await db.Users.AsNoTracking()
                .AnyAsync(u => u.EmailNormalized == normalized && u.Id != WellKnownUsers.OwnerId, ct)
                .ConfigureAwait(false);
            if (emailInUse)
                return new InitialSetupResult(InitialSetupStatus.EmailInUse);

            var nowUtc = DateTime.UtcNow;
            owner!.Email = trimmedEmail;
            owner.EmailNormalized = normalized;
            owner.DisplayName = trimmedDisplayName;
            owner.PasswordHash = PasswordHasher.HashPassword(owner, password);
            owner.LastLoginAtUtc = nowUtc;

            var session = CreateSession(owner.Id, ip, userAgent, nowUtc);
            db.Sessions.Add(session);

            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            catch (DbUpdateConcurrencyException)
            {
                return new InitialSetupResult(InitialSetupStatus.AlreadyCompleted);
            }

            InvalidateUser(owner.Id);
            return new InitialSetupResult(InitialSetupStatus.Succeeded, session);
        }
        finally
        {
            _setupLock.Release();
        }
    }

    public async Task<PasswordLoginResult> LoginWithPasswordAsync(
        string email,
        string password,
        string? ip,
        string? userAgent,
        CancellationToken ct)
    {
        // No account has a longer address, and the failed-attempt tracker below keeps the address in memory.
        if (email is { Length: > MaximumEmailLength })
            return new PasswordLoginResult(PasswordLoginStatus.InvalidCredentials);

        var normalized = User.Normalize(email);
        var nowUtc = DateTime.UtcNow;
        var options = _options.CurrentValue;
        var window = TimeSpan.FromMinutes(options.PasswordLoginLockoutWindowMinutes);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var user = string.IsNullOrEmpty(normalized)
            ? null
            : await db.Users
                .FirstOrDefaultAsync(u => u.EmailNormalized == normalized && !u.IsDisabled, ct)
                .ConfigureAwait(false);

        if (user is not null)
        {
            if (IsPasswordLoginRateLimited(user.Id, nowUtc, options.PasswordLoginMaxFailedAttempts, window, out var accountRetryAfter))
                return new PasswordLoginResult(PasswordLoginStatus.RateLimited, RetryAfterSeconds: accountRetryAfter);
        }
        else if (!string.IsNullOrEmpty(normalized)
            && IsPasswordLoginRateLimited(normalized, nowUtc, options.PasswordLoginMaxFailedAttempts, window, out var unknownRetryAfter))
        {
            return new PasswordLoginResult(PasswordLoginStatus.RateLimited, RetryAfterSeconds: unknownRetryAfter);
        }

        var candidate = password ?? string.Empty;
        var validLength = candidate.Length >= MinimumPasswordLength && candidate.Length <= MaximumPasswordLength;
        var canVerifyReal = user is not null && !string.IsNullOrEmpty(user.PasswordHash) && validLength;

        PasswordVerificationResult verification;
        if (canVerifyReal)
        {
            verification = PasswordHasher.VerifyHashedPassword(user!, user!.PasswordHash!, candidate);
        }
        else
        {
            // Run the same PBKDF2 verification against a dummy hash so unknown emails, disabled
            // accounts, passwordless accounts, and short passwords take the same work as a wrong password.
            var dummyCandidate = candidate.Length <= MaximumPasswordLength ? candidate : "invalid-length-password";
            _ = PasswordHasher.VerifyHashedPassword(DummyPasswordUser, DummyPasswordHash, dummyCandidate);
            verification = PasswordVerificationResult.Failed;
        }

        if (verification == PasswordVerificationResult.Failed)
        {
            if (user is not null)
                RecordFailedPasswordAttempt(user.Id, nowUtc, window);
            else if (!string.IsNullOrEmpty(normalized))
                RecordFailedPasswordAttempt(normalized, nowUtc, window);
            return new PasswordLoginResult(PasswordLoginStatus.InvalidCredentials);
        }

        if (verification == PasswordVerificationResult.SuccessRehashNeeded)
            user!.PasswordHash = PasswordHasher.HashPassword(user, candidate);

        user!.LastLoginAtUtc = nowUtc;
        var session = CreateSession(user.Id, ip, userAgent, nowUtc);
        db.Sessions.Add(session);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The password was changed or removed after this one was checked against it.
            return new PasswordLoginResult(PasswordLoginStatus.InvalidCredentials);
        }

        ClearFailedPasswordAttempts(user.Id);
        return new PasswordLoginResult(PasswordLoginStatus.Succeeded, session);
    }

    public async Task<UpdatePasswordResult> SetPasswordAsync(
        Guid userId,
        string? currentPassword,
        string newPassword,
        bool revokeOtherSessions,
        Guid? currentSessionId,
        CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var result = await db.WithUserLockedAsync(userId, async () =>
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct).ConfigureAwait(false);
            if (user is null || user.IsDisabled || user.Role == UserRole.Demo)
                return new UpdatePasswordResult(UpdatePasswordStatus.UserUnavailable);

            var nowUtc = DateTime.UtcNow;
            if (!string.IsNullOrEmpty(user.PasswordHash))
            {
                var check = CheckCurrentPassword(user, currentPassword, nowUtc, out var retryAfter);
                if (check != CurrentPasswordCheck.Correct)
                {
                    return new UpdatePasswordResult(check switch
                    {
                        CurrentPasswordCheck.Missing => UpdatePasswordStatus.CurrentPasswordRequired,
                        CurrentPasswordCheck.RateLimited => UpdatePasswordStatus.RateLimited,
                        _ => UpdatePasswordStatus.InvalidCurrentPassword,
                    }, RetryAfterSeconds: retryAfter);
                }
            }

            if (string.IsNullOrEmpty(newPassword) || newPassword.Length < MinimumPasswordLength)
                return new UpdatePasswordResult(UpdatePasswordStatus.PasswordTooShort);
            if (newPassword.Length > MaximumPasswordLength)
                return new UpdatePasswordResult(UpdatePasswordStatus.PasswordTooLong);

            if (revokeOtherSessions)
                await EndOpenPairingsAsync(db, user.Id, nowUtc, ct).ConfigureAwait(false);
            user.PasswordHash = PasswordHasher.HashPassword(user, newPassword);

            var revokedCount = 0;
            if (revokeOtherSessions)
            {
                var others = await db.Sessions
                    .Where(s => s.UserId == user.Id
                        && s.RevokedAtUtc == null
                        && s.ExpiresAtUtc > nowUtc
                        && (!currentSessionId.HasValue || s.Id != currentSessionId.Value))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                foreach (var session in others)
                    session.RevokedAtUtc = nowUtc;
                revokedCount = others.Count;
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new UpdatePasswordResult(UpdatePasswordStatus.Succeeded, RevokedOtherSessions: revokedCount);
        }, ct).ConfigureAwait(false);

        // Also after a refusal: a commit whose reply was lost is run again and then finds the new password.
        InvalidateUser(userId);
        return result;
    }

    public async Task<RemovePasswordResult> RemovePasswordAsync(
        Guid userId, string? currentPassword, Guid? currentSessionId, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var result = await db.WithUserLockedAsync(userId, async () =>
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct).ConfigureAwait(false);
            if (user is null || user.IsDisabled || user.Role == UserRole.Demo)
                return new RemovePasswordResult(RemovePasswordStatus.UserUnavailable);

            if (string.IsNullOrEmpty(user.PasswordHash))
                return new RemovePasswordResult(RemovePasswordStatus.Succeeded);

            var hasEmailDelivery = !_sender.IsConsoleFallback;
            var hasPasskey = await db.WebAuthnCredentials.AsNoTracking()
                .AnyAsync(c => c.UserId == user.Id, ct)
                .ConfigureAwait(false);
            if (!hasEmailDelivery && !hasPasskey)
                return new RemovePasswordResult(RemovePasswordStatus.NoFallbackMethod);

            // Without this, any session could remove the password and then set a new one, which makes asking
            // for the current password on a change worthless. Someone who forgot it signs in again instead.
            var nowUtc = DateTime.UtcNow;
            var signedInSince = nowUtc - RecentSignIn;
            var signedInJustNow = currentSessionId is { } sessionId
                && await db.Sessions
                    .AnyAsync(s => s.Id == sessionId && s.UserId == user.Id && s.IssuedAtUtc >= signedInSince
                        && s.RevokedAtUtc == null && s.ExpiresAtUtc > nowUtc, ct)
                    .ConfigureAwait(false);
            var retryAfter = (int?)null;
            var check = signedInJustNow && string.IsNullOrEmpty(currentPassword)
                ? CurrentPasswordCheck.Correct
                : CheckCurrentPassword(user, currentPassword, nowUtc, out retryAfter);
            if (check != CurrentPasswordCheck.Correct)
            {
                return new RemovePasswordResult(check switch
                {
                    CurrentPasswordCheck.Missing => RemovePasswordStatus.CurrentPasswordRequired,
                    CurrentPasswordCheck.RateLimited => RemovePasswordStatus.RateLimited,
                    _ => RemovePasswordStatus.InvalidCurrentPassword,
                }, retryAfter);
            }

            user.PasswordHash = null;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new RemovePasswordResult(RemovePasswordStatus.Succeeded);
        }, ct).ConfigureAwait(false);

        InvalidateUser(userId);
        return result;
    }

    /// <summary>How long a new session counts as proof of who the user is, in place of the current password.</summary>
    private static readonly TimeSpan RecentSignIn = TimeSpan.FromMinutes(15);

    private enum CurrentPasswordCheck { Correct, Missing, Wrong, RateLimited }

    /// <summary>Verifies the password of a signed-in user under the same rate limit as password sign-in.</summary>
    private CurrentPasswordCheck CheckCurrentPassword(
        User user, string? currentPassword, DateTime nowUtc, out int? retryAfterSeconds)
    {
        retryAfterSeconds = null;
        var options = _options.CurrentValue;
        var window = TimeSpan.FromMinutes(options.PasswordLoginLockoutWindowMinutes);

        if (IsPasswordLoginRateLimited(
                user.Id, nowUtc, options.PasswordLoginMaxFailedAttempts, window, out var retryAfter))
        {
            retryAfterSeconds = retryAfter;
            return CurrentPasswordCheck.RateLimited;
        }

        if (string.IsNullOrEmpty(currentPassword))
            return CurrentPasswordCheck.Missing;

        PasswordVerificationResult verification;
        if (currentPassword.Length <= MaximumPasswordLength)
        {
            verification = PasswordHasher.VerifyHashedPassword(user, user.PasswordHash!, currentPassword);
        }
        else
        {
            _ = PasswordHasher.VerifyHashedPassword(DummyPasswordUser, DummyPasswordHash, "invalid-length-password");
            verification = PasswordVerificationResult.Failed;
        }

        if (verification == PasswordVerificationResult.Failed)
        {
            RecordFailedPasswordAttempt(user.Id, nowUtc, window);
            return CurrentPasswordCheck.Wrong;
        }

        ClearFailedPasswordAttempts(user.Id);
        return CurrentPasswordCheck.Correct;
    }

    private async Task<bool> IsSetupRequiredAsync(MusicHoarderDbContext db, User? owner, CancellationToken ct)
    {
        // A configured owner address says whose instance this is. That person signs in by magic link;
        // without this check, the first stranger to open a public instance could claim it.
        var configured = _options.CurrentValue.OwnerEmail?.Trim();
        if (!string.IsNullOrEmpty(configured)
            && !string.Equals(configured, WellKnownUsers.OwnerDefaultEmail, StringComparison.OrdinalIgnoreCase))
            return false;

        if (owner is null || owner.IsDisabled)
            return false;
        if (owner.LastLoginAtUtc is not null || !string.IsNullOrEmpty(owner.PasswordHash))
            return false;

        var hasPasskeys = await db.WebAuthnCredentials.AsNoTracking()
            .AnyAsync(c => c.UserId == owner.Id, ct)
            .ConfigureAwait(false);
        return !hasPasskeys;
    }

    private bool IsPasswordLoginRateLimited(
        Guid userId,
        DateTime nowUtc,
        int maxAttempts,
        TimeSpan window,
        out int retryAfterSeconds) =>
        IsPasswordLoginRateLimited(_accountPasswordAttempts, userId, nowUtc, maxAttempts, window, out retryAfterSeconds);

    private bool IsPasswordLoginRateLimited(
        string normalizedEmail,
        DateTime nowUtc,
        int maxAttempts,
        TimeSpan window,
        out int retryAfterSeconds) =>
        IsPasswordLoginRateLimited(_passwordAttempts, normalizedEmail, nowUtc, maxAttempts, window, out retryAfterSeconds);

    private static bool IsPasswordLoginRateLimited<TKey>(
        ConcurrentDictionary<TKey, PasswordAttemptBucket> tracker,
        TKey key,
        DateTime nowUtc,
        int maxAttempts,
        TimeSpan window,
        out int retryAfterSeconds)
        where TKey : notnull
    {
        retryAfterSeconds = 0;
        if (!tracker.TryGetValue(key, out var bucket))
            return false;

        var cutoff = nowUtc - window;
        lock (bucket.Sync)
        {
            bucket.FailedAtUtc.RemoveAll(t => t <= cutoff);
            if (bucket.FailedAtUtc.Count < maxAttempts)
                return false;

            var oldest = bucket.FailedAtUtc[0];
            var remaining = (oldest + window) - nowUtc;
            retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds));
            return true;
        }
    }

    private void RecordFailedPasswordAttempt(Guid userId, DateTime nowUtc, TimeSpan window) =>
        RecordFailedPasswordAttempt(_accountPasswordAttempts, userId, nowUtc, window);

    internal void RecordFailedPasswordAttempt(string normalizedEmail, DateTime nowUtc, TimeSpan window)
    {
        if (_passwordAttempts.Count >= MaxTrackedAttemptBuckets)
        {
            PruneStalePasswordAttemptBuckets(nowUtc - window);
            EvictOldestPasswordAttemptBuckets();
        }

        RecordFailedPasswordAttempt(_passwordAttempts, normalizedEmail, nowUtc, window);
    }

    private static void RecordFailedPasswordAttempt<TKey>(
        ConcurrentDictionary<TKey, PasswordAttemptBucket> tracker,
        TKey key,
        DateTime nowUtc,
        TimeSpan window)
        where TKey : notnull
    {
        var bucket = tracker.GetOrAdd(key, static _ => new PasswordAttemptBucket());
        var cutoff = nowUtc - window;
        lock (bucket.Sync)
        {
            bucket.FailedAtUtc.RemoveAll(t => t <= cutoff);
            bucket.FailedAtUtc.Add(nowUtc);
        }
    }

    private void ClearFailedPasswordAttempts(Guid userId) =>
        _accountPasswordAttempts.TryRemove(userId, out _);

    private void PruneStalePasswordAttemptBuckets(DateTime cutoffUtc)
    {
        foreach (var pair in _passwordAttempts)
        {
            var isEmpty = false;
            lock (pair.Value.Sync)
            {
                pair.Value.FailedAtUtc.RemoveAll(t => t <= cutoffUtc);
                isEmpty = pair.Value.FailedAtUtc.Count == 0;
            }
            if (isEmpty)
                _passwordAttempts.TryRemove(pair.Key, out _);
        }
    }

    /// <summary>Keeps the tracker bounded when someone sends more live addresses than it holds.</summary>
    private void EvictOldestPasswordAttemptBuckets()
    {
        var excess = _passwordAttempts.Count - MaxTrackedAttemptBuckets + 1;
        if (excess <= 0)
            return;

        var oldest = _passwordAttempts
            .Select(pair => (pair.Key, LastFailure: LastFailureOf(pair.Value)))
            .OrderBy(entry => entry.LastFailure)
            .Take(excess)
            .ToList();
        foreach (var (key, _) in oldest)
            _passwordAttempts.TryRemove(key, out _);

        static DateTime LastFailureOf(PasswordAttemptBucket bucket)
        {
            lock (bucket.Sync)
                return bucket.FailedAtUtc.Count == 0 ? DateTime.MinValue : bucket.FailedAtUtc[^1];
        }
    }

    internal int TrackedPasswordAttemptBuckets => _passwordAttempts.Count;

    private sealed class PasswordAttemptBucket
    {
        public object Sync { get; } = new();
        public List<DateTime> FailedAtUtc { get; } = new();
    }

    /// <summary>The user agent, cut to what the column holds.</summary>
    internal static string? ClampUserAgent(string? userAgent) => userAgent.Truncate(512);

    private Session CreateSession(Guid userId, string? ip, string? userAgent, DateTime nowUtc) =>
        BuildSession(userId, ip, userAgent, nowUtc, _options.CurrentValue.SessionLifetimeDays);

    internal static Session BuildSession(Guid userId, string? ip, string? userAgent, DateTime nowUtc, int lifetimeDays) =>
        new()
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            IssuedAtUtc = nowUtc,
            ExpiresAtUtc = nowUtc.AddDays(lifetimeDays),
            IpAddress = ip,
            UserAgent = ClampUserAgent(userAgent),
        };

    private static string BuildCallbackUrl(string frontendBaseUrl, string rawToken, bool forApp)
    {
        var b = frontendBaseUrl.TrimEnd('/');
        var url = $"{b}/auth/callback?token={Uri.EscapeDataString(rawToken)}";
        // `url` rides along so the handoff page can hand the app an origin that doesn't depend
        // on how the frontend reconstructs its own (ORIGIN env, proxy headers).
        if (forApp) url += $"&client=app&url={Uri.EscapeDataString(b)}";
        return url;
    }

    internal static string GenerateRawToken()
    {
        // 32 bytes of entropy → 43-char base64-url string. URL-safe characters only.
        return Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
    }

    internal static byte[] Sha256(string value) =>
        SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value));

    public async Task<PairingTokenCreateResult> CreatePairingTokenAsync(
        Guid userId,
        string origin,
        string? ip,
        string? userAgent,
        CancellationToken ct)
    {
        var normalizedOrigin = NormalizeOrigin(origin);
        if (normalizedOrigin is null)
            return new PairingTokenCreateResult(PairingTokenCreateStatus.InvalidOrigin);

        var nowUtc = DateTime.UtcNow;
        var opts = _options.CurrentValue;
        var window = TimeSpan.FromMinutes(Math.Clamp(opts.PairingRateLimitWindowMinutes, 1, 60));
        var retryAfter = CheckAndRecordRateLimit($"pair-create:{userId:N}", opts.PairingCreateLimitPerWindow, window, nowUtc);
        if (retryAfter is > 0)
            return new PairingTokenCreateResult(PairingTokenCreateStatus.RateLimited, RetryAfterSeconds: retryAfter);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var user = await db.Users
            .FirstOrDefaultAsync(u => u.Id == userId && !u.IsDisabled && u.DeletedAtUtc == null, ct)
            .ConfigureAwait(false);
        if (user is null || user.Role == UserRole.Demo)
            return new PairingTokenCreateResult(PairingTokenCreateStatus.UserUnavailable);

        // Revoke any prior unconsumed pairing tokens for this user so only the newest QR code is valid.
        var prior = await db.PairingTokens
            .Where(t => t.UserId == user.Id && t.ConsumedAtUtc == null && t.ExpiresAtUtc > nowUtc)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        foreach (var existing in prior)
            existing.ConsumedAtUtc = nowUtc;

        var ttlMinutes = Math.Clamp(opts.PairingTokenTtlMinutes, 1, 5);
        var expiresAtUtc = nowUtc.AddMinutes(ttlMinutes);
        var rawToken = GenerateRawToken();
        var entity = new PairingToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = Sha256(rawToken),
            Origin = normalizedOrigin,
            IssuedAtUtc = nowUtc,
            ExpiresAtUtc = expiresAtUtc,
            RequestedFromIp = ClampIp(ip),
            RequestedUserAgent = ClampUserAgent(userAgent),
        };
        db.PairingTokens.Add(entity);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        return new PairingTokenCreateResult(
            PairingTokenCreateStatus.Succeeded,
            RawToken: rawToken,
            Origin: normalizedOrigin,
            ExpiresAtUtc: expiresAtUtc,
            TtlSeconds: ttlMinutes * 60);
    }

    public async Task<PairingExchangeResult> ExchangePairingTokenAsync(
        string rawToken,
        string? expectedOrigin,
        string? ip,
        string? userAgent,
        CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        var opts = _options.CurrentValue;
        var window = TimeSpan.FromMinutes(Math.Clamp(opts.PairingRateLimitWindowMinutes, 1, 60));
        var ipKey = NormalizeIpKey(ip);
        var retryAfter = CheckAndRecordRateLimit($"pair-exchange:{ipKey}", opts.PairingExchangeLimitPerIpPerWindow, window, nowUtc);
        if (retryAfter is > 0)
            return new PairingExchangeResult(PairingExchangeStatus.RateLimited, RetryAfterSeconds: retryAfter);

        if (string.IsNullOrWhiteSpace(rawToken))
            return new PairingExchangeResult(PairingExchangeStatus.InvalidOrExpired);

        var hash = Sha256(rawToken.Trim());
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var token = await db.PairingTokens
            .Include(t => t.User)
            .FirstOrDefaultAsync(t => t.TokenHash == hash, ct)
            .ConfigureAwait(false);

        if (token is null || !token.IsConsumable(nowUtc) || token.User is null || token.User.IsDisabled || token.User.DeletedAtUtc != null || token.User.Role == UserRole.Demo)
            return new PairingExchangeResult(PairingExchangeStatus.InvalidOrExpired);

        if (!string.IsNullOrWhiteSpace(expectedOrigin))
        {
            var normalizedExpected = NormalizeOrigin(expectedOrigin);
            if (normalizedExpected is null || !string.Equals(normalizedExpected, token.Origin, StringComparison.OrdinalIgnoreCase))
                return new PairingExchangeResult(PairingExchangeStatus.InvalidOrExpired);
        }

        token.ConsumedAtUtc = nowUtc;
        token.User.LastLoginAtUtc = nowUtc;
        var session = CreateSession(token.UserId, ip, userAgent, nowUtc);
        db.Sessions.Add(session);

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            return new PairingExchangeResult(PairingExchangeStatus.InvalidOrExpired);
        }

        return new PairingExchangeResult(PairingExchangeStatus.Succeeded, Session: session);
    }

    public async Task<QuickConnectInitiateResult> InitiateQuickConnectAsync(
        string? ip,
        string? userAgent,
        CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        var opts = _options.CurrentValue;
        var window = TimeSpan.FromMinutes(Math.Clamp(opts.PairingRateLimitWindowMinutes, 1, 60));
        var ipKey = NormalizeIpKey(ip);
        var retryAfter = CheckAndRecordRateLimit($"qc-init:{ipKey}", opts.QuickConnectInitiateLimitPerIpPerWindow, window, nowUtc);
        if (retryAfter is > 0)
            return new QuickConnectInitiateResult(QuickConnectInitiateStatus.RateLimited, RetryAfterSeconds: retryAfter);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        // Clean up expired rows to keep CodeHash space fresh and table bounded.
        var expired = await db.QuickConnectRequests
            .Where(r => r.ExpiresAtUtc <= nowUtc)
            .OrderBy(r => r.ExpiresAtUtc)
            .Take(100)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (expired.Count > 0)
        {
            db.QuickConnectRequests.RemoveRange(expired);
            await db.SaveSkippingVanishedRowsAsync(ct).ConfigureAwait(false);
        }

        var ttlMinutes = Math.Clamp(opts.QuickConnectTtlMinutes, 1, 5);
        var expiresAtUtc = nowUtc.AddMinutes(ttlMinutes);
        var secret = GenerateRawToken();
        var secretHash = Sha256(secret);

        for (var attempt = 0; attempt < 8; attempt++)
        {
            var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            var codeHash = Sha256(code);
            var exists = await db.QuickConnectRequests
                .AnyAsync(r => r.CodeHash == codeHash, ct)
                .ConfigureAwait(false);
            if (exists) continue;

            var entity = new QuickConnectRequest
            {
                Id = Guid.NewGuid(),
                CodeHash = codeHash,
                SecretHash = secretHash,
                Status = QuickConnectStatus.Pending,
                IssuedAtUtc = nowUtc,
                ExpiresAtUtc = expiresAtUtc,
                RequestedFromIp = ClampIp(ip),
                RequestedUserAgent = ClampUserAgent(userAgent),
            };
            db.QuickConnectRequests.Add(entity);
            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                return new QuickConnectInitiateResult(
                    QuickConnectInitiateStatus.Succeeded,
                    Code: code,
                    Secret: secret,
                    ExpiresAtUtc: expiresAtUtc,
                    TtlSeconds: ttlMinutes * 60);
            }
            catch (DbUpdateException)
            {
                db.Entry(entity).State = EntityState.Detached;
            }
        }

        return new QuickConnectInitiateResult(QuickConnectInitiateStatus.RateLimited, RetryAfterSeconds: 5);
    }

    public async Task<QuickConnectDecisionResult> RespondQuickConnectAsync(
        Guid userId,
        string code,
        bool approve,
        CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        var opts = _options.CurrentValue;
        var window = TimeSpan.FromMinutes(Math.Clamp(opts.PairingRateLimitWindowMinutes, 1, 60));

        var userRetry = CheckAndRecordRateLimit($"qc-approve-user:{userId:N}", opts.QuickConnectApproveLimitPerWindow, window, nowUtc);
        if (userRetry is > 0)
            return new QuickConnectDecisionResult(QuickConnectDecisionStatus.RateLimited, RetryAfterSeconds: userRetry);

        var normalizedCode = NormalizeQuickConnectCode(code);
        if (normalizedCode is null)
            return new QuickConnectDecisionResult(QuickConnectDecisionStatus.InvalidOrExpired);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var user = await db.Users
            .FirstOrDefaultAsync(u => u.Id == userId && !u.IsDisabled && u.DeletedAtUtc == null, ct)
            .ConfigureAwait(false);
        if (user is null || user.Role == UserRole.Demo)
            return new QuickConnectDecisionResult(QuickConnectDecisionStatus.UserUnavailable);

        var codeHash = Sha256(normalizedCode);
        var request = await db.QuickConnectRequests
            .FirstOrDefaultAsync(r => r.CodeHash == codeHash, ct)
            .ConfigureAwait(false);

        if (request is null || !request.IsPending(nowUtc))
            return new QuickConnectDecisionResult(QuickConnectDecisionStatus.InvalidOrExpired);

        request.Status = approve ? QuickConnectStatus.Approved : QuickConnectStatus.Denied;
        request.ApprovedByUserId = user.Id;
        request.ApprovedAtUtc = nowUtc;

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            return new QuickConnectDecisionResult(QuickConnectDecisionStatus.InvalidOrExpired);
        }

        return new QuickConnectDecisionResult(approve ? QuickConnectDecisionStatus.Approved : QuickConnectDecisionStatus.Denied);
    }

    public async Task<QuickConnectPollResult> PollQuickConnectAsync(
        string secret,
        string? ip,
        string? userAgent,
        CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        var opts = _options.CurrentValue;
        var window = TimeSpan.FromMinutes(Math.Clamp(opts.PairingRateLimitWindowMinutes, 1, 60));
        if (string.IsNullOrWhiteSpace(secret))
            return new QuickConnectPollResult(QuickConnectPollStatus.InvalidOrExpired);

        // Counted per request, not per address: on a server without a reverse proxy every phone in the
        // house shares one address, and two of them waiting at once would use the limit up.
        var secretHash = Sha256(secret.Trim());
        var retryAfter = CheckAndRecordRateLimit(
            $"qc-poll:{Convert.ToHexString(secretHash)}", opts.QuickConnectPollLimitPerIpPerWindow, window, nowUtc);
        if (retryAfter is > 0)
            return new QuickConnectPollResult(QuickConnectPollStatus.RateLimited, RetryAfterSeconds: retryAfter);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var request = await db.QuickConnectRequests
            .Include(r => r.ApprovedByUser)
            .FirstOrDefaultAsync(r => r.SecretHash == secretHash, ct)
            .ConfigureAwait(false);

        if (request is null || request.ConsumedAtUtc is not null || request.ExpiresAtUtc <= nowUtc)
            return new QuickConnectPollResult(QuickConnectPollStatus.InvalidOrExpired);

        if (request.Status == QuickConnectStatus.Pending)
            return new QuickConnectPollResult(QuickConnectPollStatus.Pending, ExpiresAtUtc: request.ExpiresAtUtc);

        if (request.Status == QuickConnectStatus.Denied)
        {
            request.ConsumedAtUtc = nowUtc;
            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            catch (DbUpdateConcurrencyException)
            {
                return new QuickConnectPollResult(QuickConnectPollStatus.InvalidOrExpired);
            }
            return new QuickConnectPollResult(QuickConnectPollStatus.Denied);
        }

        if (!request.IsConsumable(nowUtc) || request.ApprovedByUser is null || request.ApprovedByUser.IsDisabled || request.ApprovedByUser.DeletedAtUtc != null || request.ApprovedByUser.Role == UserRole.Demo)
            return new QuickConnectPollResult(QuickConnectPollStatus.InvalidOrExpired);

        request.Status = QuickConnectStatus.Consumed;
        request.ConsumedAtUtc = nowUtc;
        request.ApprovedByUser.LastLoginAtUtc = nowUtc;
        var session = CreateSession(request.ApprovedByUserId!.Value, ip, userAgent, nowUtc);
        db.Sessions.Add(session);

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            return new QuickConnectPollResult(QuickConnectPollStatus.InvalidOrExpired);
        }

        return new QuickConnectPollResult(QuickConnectPollStatus.Approved, Session: session);
    }

    /// <summary>
    /// Ends the QR codes and approved Quick Connect codes of an account that is being signed out
    /// everywhere: each could still make a session. Run it before the sessions are read. One that is
    /// spent at this moment has then either saved its session, which that read finds, or fails.
    /// </summary>
    private static async Task EndOpenPairingsAsync(MusicHoarderDbContext db, Guid userId, DateTime nowUtc, CancellationToken ct)
    {
        var tokens = await db.PairingTokens
            .Where(t => t.UserId == userId && t.ConsumedAtUtc == null && t.ExpiresAtUtc > nowUtc)
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var token in tokens)
        {
            token.ConsumedAtUtc = nowUtc;
            await SaveUnlessSpentAsync(token).ConfigureAwait(false);
        }

        var requests = await db.QuickConnectRequests
            .Where(r => r.ApprovedByUserId == userId && r.Status == QuickConnectStatus.Approved
                && r.ConsumedAtUtc == null && r.ExpiresAtUtc > nowUtc)
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var request in requests)
        {
            request.ConsumedAtUtc = nowUtc;
            await SaveUnlessSpentAsync(request).ConfigureAwait(false);
        }

        async Task SaveUnlessSpentAsync(object row)
        {
            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            catch (DbUpdateConcurrencyException)
            {
                db.Entry(row).State = EntityState.Detached;
            }
        }
    }

    internal static string? NormalizeOrigin(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)) return null;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return null;
        if (string.IsNullOrWhiteSpace(uri.Host)) return null;

        var scheme = uri.Scheme.ToLowerInvariant();
        var host = uri.Host.ToLowerInvariant();
        var portPart = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
        return $"{scheme}://{host}{portPart}";
    }

    internal static string? NormalizeQuickConnectCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        Span<char> digits = stackalloc char[6];
        var count = 0;
        foreach (var ch in raw)
        {
            if (char.IsWhiteSpace(ch) || ch == '-') continue;
            if (ch < '0' || ch > '9') return null;
            if (count >= 6) return null;
            digits[count++] = ch;
        }
        return count == 6 ? new string(digits) : null;
    }

    private static string NormalizeIpKey(string? ip) =>
        string.IsNullOrWhiteSpace(ip) ? "unknown" : ip.Trim().ToLowerInvariant();

    private static string? ClampIp(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return null;
        var trimmed = ip.Trim();
        return trimmed.Length <= 64 ? trimmed : trimmed[..64];
    }

    private int? CheckAndRecordRateLimit(string key, int maxAttempts, TimeSpan window, DateTime nowUtc)
    {
        var cutoff = nowUtc - window;
        if (_pairingRateLimits.Count >= MaxTrackedAttemptBuckets && !_pairingRateLimits.ContainsKey(key))
        {
            SweepPairingRateLimits(cutoff);
            if (_pairingRateLimits.Count >= MaxTrackedAttemptBuckets)
            {
                var oldest = _pairingRateLimits.Keys.Take(Math.Max(1, _pairingRateLimits.Count - MaxTrackedAttemptBuckets + 1)).ToList();
                foreach (var k in oldest)
                    _pairingRateLimits.TryRemove(k, out _);
            }
        }

        var bucket = _pairingRateLimits.GetOrAdd(key, _ => new PasswordAttemptBucket());
        lock (bucket.Sync)
        {
            bucket.FailedAtUtc.RemoveAll(t => t <= cutoff);
            if (bucket.FailedAtUtc.Count >= maxAttempts)
            {
                var oldest = bucket.FailedAtUtc[0];
                var retryAfter = Math.Max(1, (int)Math.Ceiling((oldest + window - nowUtc).TotalSeconds));
                return retryAfter;
            }
            bucket.FailedAtUtc.Add(nowUtc);
            return null;
        }
    }

    private void SweepPairingRateLimits(DateTime cutoff)
    {
        foreach (var pair in _pairingRateLimits)
        {
            bool empty;
            lock (pair.Value.Sync)
            {
                pair.Value.FailedAtUtc.RemoveAll(t => t <= cutoff);
                empty = pair.Value.FailedAtUtc.Count == 0;
            }
            if (empty)
                _pairingRateLimits.TryRemove(pair.Key, out _);
        }
    }
}
