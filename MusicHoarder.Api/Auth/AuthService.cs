using System.Collections.Concurrent;
using System.Security.Cryptography;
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
            RequestedUserAgent = userAgent,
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
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send magic link for {Email}", user.Email);
            throw;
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
        await SaveSkippingVanishedRowsAsync(db, ct).ConfigureAwait(false);

        // A dropped session must stop working on its next request, not after the cache TTL.
        foreach (var session in overLimit) InvalidateSession(session.Id);
    }

    /// <summary>
    /// Saves, leaving out any row another writer removed first. A demo session can be trimmed
    /// while a logout or another process holds it, and that must not undo the rest of the save.
    /// </summary>
    private static async Task SaveSkippingVanishedRowsAsync(MusicHoarderDbContext db, CancellationToken ct)
    {
        // Postgres names one vanished row per failed save, so this goes round once per such row.
        // It ends because every round takes at least one tracked row out.
        while (true)
        {
            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                return;
            }
            catch (DbUpdateConcurrencyException ex) when (ex.Entries.Count > 0)
            {
                foreach (var entry in ex.Entries) entry.State = EntityState.Detached;
            }
        }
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
        await SaveSkippingVanishedRowsAsync(db, ct).ConfigureAwait(false);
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
        await RemovePushRegistrationsAsync(db, session.UserId, revokedUtc, ct).ConfigureAwait(false);
        await SaveSkippingVanishedRowsAsync(db, ct).ConfigureAwait(false);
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

        return new InvitePeekResult(inviter?.DisplayName ?? "The owner", invite.Email);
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

    private Session CreateSession(Guid userId, string? ip, string? userAgent, DateTime nowUtc) =>
        new()
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            IssuedAtUtc = nowUtc,
            ExpiresAtUtc = nowUtc.AddDays(_options.CurrentValue.SessionLifetimeDays),
            IpAddress = ip,
            UserAgent = userAgent,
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
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    internal static byte[] Sha256(string value) =>
        SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value));
}
