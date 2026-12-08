using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Auth;

/// <summary>
/// The friend-invite lifecycle on <see cref="AuthService"/>: mint/rotate (hash-only storage),
/// peek without consuming, and accept (the one runtime path that inserts a
/// <see cref="UserRole.Member"/> user). Uniform failure for expired/revoked/consumed tokens.
/// </summary>
public class InviteLifecycleTests
{
    [Fact]
    public async Task Create_stores_hash_only_and_returns_raw_token()
    {
        var (svc, ctx) = MakeService();

        var minted = await svc.CreateOrRotateInviteAsync(TestUsers.OwnerId, "pal@example.com", default);

        Assert.NotNull(minted);
        Assert.False(string.IsNullOrWhiteSpace(minted!.RawToken));
        await using var db = ctx();
        var invite = Assert.Single(await db.Invites.ToListAsync());
        Assert.Equal("pal@example.com", invite.Email);
        Assert.Equal(User.Normalize("pal@example.com"), invite.EmailNormalized);
        Assert.Equal(AuthService.Sha256(minted.RawToken), invite.TokenHash);
        Assert.Null(invite.ConsumedAtUtc);
        Assert.True(invite.ExpiresAtUtc > DateTime.UtcNow);
    }

    [Fact]
    public async Task Create_again_rotates_token_in_place_and_kills_old_link()
    {
        var (svc, ctx) = MakeService();

        var first = await svc.CreateOrRotateInviteAsync(TestUsers.OwnerId, "pal@example.com", default);
        var second = await svc.CreateOrRotateInviteAsync(TestUsers.OwnerId, "PAL@example.com", default);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEqual(first!.RawToken, second!.RawToken);
        Assert.Equal(first.Invite.Id, second.Invite.Id); // same row, rotated

        await using var db = ctx();
        Assert.Single(await db.Invites.ToListAsync());
        Assert.Null(await svc.PeekInviteAsync(first.RawToken, default));
        Assert.NotNull(await svc.PeekInviteAsync(second.RawToken, default));
    }

    [Theory]
    [InlineData("owner@example.com")]
    [InlineData("demo@example.com")]
    public async Task Create_for_owner_or_demo_email_is_rejected(string email)
    {
        var (svc, ctx) = MakeService();

        var minted = await svc.CreateOrRotateInviteAsync(TestUsers.OwnerId, email, default);

        Assert.Null(minted);
        await using var db = ctx();
        Assert.Empty(await db.Invites.ToListAsync());
    }

    [Fact]
    public async Task Peek_returns_inviter_and_email_without_consuming()
    {
        var (svc, ctx) = MakeService();
        var minted = await svc.CreateOrRotateInviteAsync(TestUsers.OwnerId, "pal@example.com", default);

        var peek = await svc.PeekInviteAsync(minted!.RawToken, default);

        Assert.NotNull(peek);
        Assert.Equal("Owner", peek!.InviterName);
        Assert.Equal("pal@example.com", peek.Email);
        await using var db = ctx();
        Assert.Null((await db.Invites.SingleAsync()).ConsumedAtUtc);
    }

    [Fact]
    public async Task Accept_creates_friend_user_session_and_consumes()
    {
        var (svc, ctx) = MakeService();
        var minted = await svc.CreateOrRotateInviteAsync(TestUsers.OwnerId, "pal@example.com", default);

        var session = await svc.AcceptInviteAsync(minted!.RawToken, "1.2.3.4", "browser", default);

        Assert.NotNull(session);
        await using var db = ctx();
        var friend = await db.Users.SingleAsync(u => u.EmailNormalized == User.Normalize("pal@example.com"));
        Assert.Equal(UserRole.Member, friend.Role);
        Assert.False(friend.IsDisabled);
        Assert.NotNull(friend.LastLoginAtUtc);

        var invite = await db.Invites.SingleAsync();
        Assert.NotNull(invite.ConsumedAtUtc);
        Assert.Equal(friend.Id, invite.ConsumedByUserId);

        var stored = await db.Sessions.SingleAsync();
        Assert.Equal(friend.Id, stored.UserId);
    }

    [Fact]
    public async Task Accept_twice_fails_second_time()
    {
        var (svc, _) = MakeService();
        var minted = await svc.CreateOrRotateInviteAsync(TestUsers.OwnerId, "pal@example.com", default);

        Assert.NotNull(await svc.AcceptInviteAsync(minted!.RawToken, null, null, default));
        Assert.Null(await svc.AcceptInviteAsync(minted.RawToken, null, null, default));
    }

    [Fact]
    public async Task Accept_concurrent_requests_mint_only_one_session()
    {
        var barrier = new BarrierBeforeSave(participants: 2);
        var (svc, ctx) = MakeService(interceptor: barrier);
        var now = DateTime.UtcNow;
        var rawToken = AuthService.GenerateRawToken();
        await using (var seed = ctx())
        {
            seed.Invites.Add(new Invite
            {
                Id = Guid.NewGuid(),
                CreatedByUserId = TestUsers.OwnerId,
                Email = "pal@example.com",
                EmailNormalized = User.Normalize("pal@example.com"),
                TokenHash = AuthService.Sha256(rawToken),
                CreatedAtUtc = now,
                ExpiresAtUtc = now.AddHours(24),
            });
            await seed.SaveChangesAsync();
        }

        var sessions = await Task.WhenAll(
            svc.AcceptInviteAsync(rawToken, "1.1.1.1", "ua-1", default),
            svc.AcceptInviteAsync(rawToken, "2.2.2.2", "ua-2", default));

        Assert.Single(sessions, s => s is not null);
        Assert.Single(sessions, s => s is null);
    }

    [Fact]
    public async Task Accept_returns_null_when_invite_is_revoked_concurrently()
    {
        var rawToken = AuthService.GenerateRawToken();
        var inviteId = Guid.NewGuid();
        Func<MusicHoarderDbContext>? ctxRef = null;
        var revokeBeforeSave = new RunOnceBeforeSave(async () =>
        {
            await using var other = ctxRef!();
            var row = await other.Invites.SingleAsync(i => i.Id == inviteId);
            row.RevokedAtUtc = DateTime.UtcNow;
            await other.SaveChangesAsync();
        });
        var (svc, ctx) = MakeService(interceptor: revokeBeforeSave);
        ctxRef = ctx;

        var now = DateTime.UtcNow;
        await using (var seed = ctx())
        {
            seed.Invites.Add(new Invite
            {
                Id = inviteId,
                CreatedByUserId = TestUsers.OwnerId,
                Email = "pal@example.com",
                EmailNormalized = User.Normalize("pal@example.com"),
                TokenHash = AuthService.Sha256(rawToken),
                CreatedAtUtc = now,
                ExpiresAtUtc = now.AddHours(24),
            });
            await seed.SaveChangesAsync();
        }

        var session = await svc.AcceptInviteAsync(rawToken, "1.1.1.1", "ua", default);
        Assert.Null(session);
    }

    [PostgresFact]
    public async Task Accept_concurrent_requests_mint_only_one_session_on_postgres()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var now = DateTime.UtcNow;
        var rawToken = AuthService.GenerateRawToken();
        await using (var seed = database.NewContext())
        {
            seed.Invites.Add(new Invite
            {
                Id = Guid.NewGuid(),
                CreatedByUserId = WellKnownUsers.OwnerId,
                Email = "pal@example.com",
                EmailNormalized = User.Normalize("pal@example.com"),
                TokenHash = AuthService.Sha256(rawToken),
                CreatedAtUtc = now,
                ExpiresAtUtc = now.AddHours(24),
            });
            await seed.SaveChangesAsync();
        }

        var barrier = new BarrierBeforeSave(participants: 2);
        var services = new ServiceCollection();
        services.AddScoped(_ => database.NewContext(null, barrier));
        var svc = new AuthService(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new ConsoleMagicLinkSender(NullLogger<ConsoleMagicLinkSender>.Instance),
            new TestHostEnvironment("Development"),
            new TestOptionsMonitor<AuthOptions>(new AuthOptions()),
            NullLogger<AuthService>.Instance);

        var sessions = await Task.WhenAll(
            svc.AcceptInviteAsync(rawToken, "1.1.1.1", "ua-1", default),
            svc.AcceptInviteAsync(rawToken, "2.2.2.2", "ua-2", default));

        var winner = Assert.Single(sessions, s => s is not null);
        Assert.Single(sessions, s => s is null);

        await using var after = database.NewContext();
        var storedSession = Assert.Single(await after.Sessions.ToListAsync());
        Assert.Equal(winner!.Id, storedSession.Id);
        var member = Assert.Single(await after.Users.Where(u => u.Role == UserRole.Member).ToListAsync());
        Assert.Equal(member.Id, storedSession.UserId);
        var invite = await after.Invites.IgnoreQueryFilters().SingleAsync();
        Assert.NotNull(invite.ConsumedAtUtc);
        Assert.Equal(member.Id, invite.ConsumedByUserId);
    }

    [PostgresFact]
    public async Task Accept_returns_null_and_rolls_back_when_invite_is_revoked_concurrently_on_postgres()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var now = DateTime.UtcNow;
        var rawToken = AuthService.GenerateRawToken();
        var inviteId = Guid.NewGuid();
        await using (var seed = database.NewContext())
        {
            seed.Invites.Add(new Invite
            {
                Id = inviteId,
                CreatedByUserId = WellKnownUsers.OwnerId,
                Email = "pal@example.com",
                EmailNormalized = User.Normalize("pal@example.com"),
                TokenHash = AuthService.Sha256(rawToken),
                CreatedAtUtc = now,
                ExpiresAtUtc = now.AddHours(24),
            });
            await seed.SaveChangesAsync();
        }

        var revokeBeforeSave = new RunOnceBeforeSave(async () =>
        {
            await using var other = database.NewContext();
            var row = await other.Invites.IgnoreQueryFilters().SingleAsync(i => i.Id == inviteId);
            row.RevokedAtUtc = DateTime.UtcNow;
            await other.SaveChangesAsync();
        });
        var services = new ServiceCollection();
        services.AddScoped(_ => database.NewContext(null, revokeBeforeSave));
        var svc = new AuthService(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new ConsoleMagicLinkSender(NullLogger<ConsoleMagicLinkSender>.Instance),
            new TestHostEnvironment("Development"),
            new TestOptionsMonitor<AuthOptions>(new AuthOptions()),
            NullLogger<AuthService>.Instance);

        var session = await svc.AcceptInviteAsync(rawToken, "1.1.1.1", "ua", default);
        Assert.Null(session);

        await using var after = database.NewContext();
        Assert.Empty(await after.Sessions.ToListAsync());
        Assert.Empty(await after.Users.Where(u => u.Role == UserRole.Member).ToListAsync());
        var invite = await after.Invites.IgnoreQueryFilters().SingleAsync();
        Assert.Null(invite.ConsumedAtUtc);
        Assert.NotNull(invite.RevokedAtUtc);
    }

    [Fact]
    public async Task Accept_unknown_revoked_or_expired_fails_uniformly()
    {
        var (svc, ctx) = MakeService();

        Assert.Null(await svc.AcceptInviteAsync("not-a-token", null, null, default));

        var revoked = await svc.CreateOrRotateInviteAsync(TestUsers.OwnerId, "revoked@example.com", default);
        await using (var db = ctx())
        {
            var row = await db.Invites.SingleAsync(i => i.Id == revoked!.Invite.Id);
            row.RevokedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        Assert.Null(await svc.AcceptInviteAsync(revoked!.RawToken, null, null, default));
        Assert.Null(await svc.PeekInviteAsync(revoked.RawToken, default));

        var expired = await svc.CreateOrRotateInviteAsync(TestUsers.OwnerId, "late@example.com", default);
        await using (var db = ctx())
        {
            var row = await db.Invites.SingleAsync(i => i.Id == expired!.Invite.Id);
            row.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }
        Assert.Null(await svc.AcceptInviteAsync(expired!.RawToken, null, null, default));
        Assert.Null(await svc.PeekInviteAsync(expired.RawToken, default));
    }

    [Fact]
    public async Task Accept_reenables_a_removed_friend_with_same_email()
    {
        var (svc, ctx) = MakeService();

        // First invite → friend exists, then the owner removes (disables) them.
        var first = await svc.CreateOrRotateInviteAsync(TestUsers.OwnerId, "pal@example.com", default);
        await svc.AcceptInviteAsync(first!.RawToken, null, null, default);
        Guid friendId;
        await using (var db = ctx())
        {
            var friend = await db.Users.SingleAsync(u => u.Role == UserRole.Member);
            friend.IsDisabled = true;
            friendId = friend.Id;
            await db.SaveChangesAsync();
        }

        // A fresh invite for the same email re-enables the same account instead of dead-ending.
        var second = await svc.CreateOrRotateInviteAsync(TestUsers.OwnerId, "pal@example.com", default);
        var session = await svc.AcceptInviteAsync(second!.RawToken, null, null, default);

        Assert.NotNull(session);
        await using var verify = ctx();
        var restored = await verify.Users.SingleAsync(u => u.Id == friendId);
        Assert.False(restored.IsDisabled);
        Assert.Equal(session!.UserId, friendId);
    }

    [Fact]
    public async Task Disabled_friend_session_is_rejected_by_ResolveSession()
    {
        var (svc, ctx) = MakeService();
        var minted = await svc.CreateOrRotateInviteAsync(TestUsers.OwnerId, "pal@example.com", default);
        var session = await svc.AcceptInviteAsync(minted!.RawToken, null, null, default);
        Assert.NotNull(await svc.ResolveSessionAsync(session!.Id, default));

        Guid friendId;
        await using (var db = ctx())
        {
            var friend = await db.Users.SingleAsync(u => u.Role == UserRole.Member);
            friend.IsDisabled = true;
            friendId = friend.Id;
            await db.SaveChangesAsync();
        }

        // Account changes go through the invalidation API (RemoveFriend/UpdateCapabilities call it):
        // the cached resolution dies immediately rather than after the cache TTL.
        svc.InvalidateUser(friendId);
        Assert.Null(await svc.ResolveSessionAsync(session.Id, default));
    }

    [Fact]
    public async Task Revoked_session_is_rejected_immediately_even_within_the_cache_ttl()
    {
        var (svc, _) = MakeService();
        var minted = await svc.CreateOrRotateInviteAsync(TestUsers.OwnerId, "pal@example.com", default);
        var session = await svc.AcceptInviteAsync(minted!.RawToken, null, null, default);

        // Resolve once so the session is in the short-TTL cache, then revoke: the next request
        // must not be served from cache.
        Assert.NotNull(await svc.ResolveSessionAsync(session!.Id, default));
        await svc.RevokeAsync(session.Id, allForUser: false, default);
        Assert.Null(await svc.ResolveSessionAsync(session.Id, default));
    }

    [Fact]
    public async Task Friend_can_request_magic_link_after_acceptance()
    {
        var (svc, ctx) = MakeService();
        var minted = await svc.CreateOrRotateInviteAsync(TestUsers.OwnerId, "pal@example.com", default);
        await svc.AcceptInviteAsync(minted!.RawToken, null, null, default);

        var link = await svc.RequestLinkAsync("pal@example.com", "http://app", null, null, null, default);

        Assert.NotNull(link);
        await using var db = ctx();
        Assert.Single(await db.MagicLinkTokens.ToListAsync());
    }

    // -- helpers --

    private static (IAuthService Service, Func<MusicHoarderDbContext> CreateCtx) MakeService(
        Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? interceptor = null)
    {
        var dbName = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        var serviceOptionsBuilder = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName);
        if (interceptor is not null)
            serviceOptionsBuilder.AddInterceptors(interceptor);
        var serviceOptions = serviceOptionsBuilder.Options;

        using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Users.AddRange(
                new User
                {
                    Id = WellKnownUsers.OwnerId,
                    Email = "owner@example.com",
                    EmailNormalized = User.Normalize("owner@example.com"),
                    DisplayName = "Owner",
                    Role = UserRole.Admin,
                    CreatedAtUtc = DateTime.UtcNow,
                },
                new User
                {
                    Id = WellKnownUsers.DemoId,
                    Email = "demo@example.com",
                    EmailNormalized = User.Normalize("demo@example.com"),
                    DisplayName = "Demo",
                    Role = UserRole.Demo,
                    CreatedAtUtc = DateTime.UtcNow,
                });
            seed.SaveChanges();
        }

        var services = new ServiceCollection();
        services.AddSingleton(serviceOptions);
        services.AddScoped(sp => new MusicHoarderDbContext(sp.GetRequiredService<DbContextOptions<MusicHoarderDbContext>>()));
        var sp = services.BuildServiceProvider();

        var auth = new AuthService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new ConsoleMagicLinkSender(NullLogger<ConsoleMagicLinkSender>.Instance),
            new TestHostEnvironment("Development"),
            new TestOptionsMonitor<AuthOptions>(new AuthOptions
            {
                OwnerEmail = "owner@example.com",
                DemoUserEmail = "demo@example.com",
                MagicLinkTtlMinutes = 15,
                SessionLifetimeDays = 30,
                InviteTtlHours = 168,
            }),
            NullLogger<AuthService>.Instance);

        MusicHoarderDbContext CreateCtx() => new(options);
        return (auth, CreateCtx);
    }

    private sealed class BarrierBeforeSave(int participants) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private int _arrived;
        private readonly TaskCompletionSource _allArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _arrived) >= participants)
                _allArrived.TrySetResult();
            else
                await _allArrived.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return result;
        }
    }

    private sealed class RunOnceBeforeSave(Func<Task> action) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private bool _ran;

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!_ran)
            {
                _ran = true;
                await action();
            }
            return result;
        }
    }

    private sealed class TestHostEnvironment(string env) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = env;
        public string ApplicationName { get; set; } = "MusicHoarder.Api.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private sealed class TestOptionsMonitor<T>(T value) : IOptionsMonitor<T> where T : class
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
