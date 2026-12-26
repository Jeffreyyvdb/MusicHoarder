using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Auth;

public class PairingAndQuickConnectTests
{
    [Fact]
    public async Task CreatePairingToken_stores_only_hash_and_expires_within_five_minutes()
    {
        var (svc, ctx) = MakeService();
        var before = DateTime.UtcNow;

        var created = await svc.CreatePairingTokenAsync(
            WellKnownUsers.OwnerId,
            "https://music.example.com/",
            "192.168.1.20",
            "TestBrowser/1.0",
            default);

        Assert.Equal(PairingTokenCreateStatus.Succeeded, created.Status);
        Assert.False(string.IsNullOrWhiteSpace(created.RawToken));
        Assert.Equal("https://music.example.com", created.Origin);
        Assert.NotNull(created.ExpiresAtUtc);
        Assert.InRange((created.ExpiresAtUtc!.Value - before).TotalMinutes, 4.9, 5.1);

        await using var db = ctx();
        var stored = await db.PairingTokens.SingleAsync();
        Assert.Equal(WellKnownUsers.OwnerId, stored.UserId);
        Assert.Equal(AuthService.Sha256(created.RawToken!), stored.TokenHash);
        Assert.NotEqual(Encoding.UTF8.GetBytes(created.RawToken!), stored.TokenHash);
        Assert.Equal("https://music.example.com", stored.Origin);
        Assert.Null(stored.ConsumedAtUtc);
    }

    [Fact]
    public async Task ExchangePairingToken_creates_session_once_and_rejects_replay()
    {
        var (svc, ctx) = MakeService();
        var created = await svc.CreatePairingTokenAsync(
            WellKnownUsers.OwnerId,
            "https://music.example.com",
            "192.168.1.20",
            "Desktop",
            default);

        var first = await svc.ExchangePairingTokenAsync(
            created.RawToken!,
            "https://music.example.com",
            "192.168.1.21",
            "Mobile",
            default);
        Assert.Equal(PairingExchangeStatus.Succeeded, first.Status);
        Assert.NotNull(first.Session);
        Assert.Equal(WellKnownUsers.OwnerId, first.Session!.UserId);

        var replay = await svc.ExchangePairingTokenAsync(
            created.RawToken!,
            "https://music.example.com",
            "192.168.1.21",
            "Mobile",
            default);
        Assert.Equal(PairingExchangeStatus.InvalidOrExpired, replay.Status);
        Assert.Null(replay.Session);

        await using var db = ctx();
        var stored = await db.PairingTokens.SingleAsync();
        Assert.NotNull(stored.ConsumedAtUtc);
        Assert.Single(await db.Sessions.ToListAsync());
    }

    [Fact]
    public async Task ExchangePairingToken_rejects_expired_and_mismatched_origin()
    {
        var (svc, ctx) = MakeService();
        var created = await svc.CreatePairingTokenAsync(
            WellKnownUsers.OwnerId,
            "https://music.example.com",
            "192.168.1.20",
            "Desktop",
            default);

        var wrongOrigin = await svc.ExchangePairingTokenAsync(
            created.RawToken!,
            "https://evil.example.com",
            "192.168.1.21",
            "Mobile",
            default);
        Assert.Equal(PairingExchangeStatus.InvalidOrExpired, wrongOrigin.Status);

        // Expire the token in persistence and verify exchange fails.
        await using (var db = ctx())
        {
            var stored = await db.PairingTokens.SingleAsync();
            stored.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }

        var expired = await svc.ExchangePairingTokenAsync(
            created.RawToken!,
            "https://music.example.com",
            "192.168.1.21",
            "Mobile",
            default);
        Assert.Equal(PairingExchangeStatus.InvalidOrExpired, expired.Status);
    }

    [Fact]
    public async Task CreatePairingToken_revokes_previous_token_and_allows_members_but_blocks_demo()
    {
        var (svc, _) = MakeService();

        var first = await svc.CreatePairingTokenAsync(WellKnownUsers.OwnerId, "https://music.example.com", "10.0.0.1", null, default);
        var second = await svc.CreatePairingTokenAsync(WellKnownUsers.OwnerId, "https://music.example.com", "10.0.0.1", null, default);

        var firstExchange = await svc.ExchangePairingTokenAsync(first.RawToken!, "https://music.example.com", "10.0.0.2", null, default);
        Assert.Equal(PairingExchangeStatus.InvalidOrExpired, firstExchange.Status);

        var secondExchange = await svc.ExchangePairingTokenAsync(second.RawToken!, "https://music.example.com", "10.0.0.2", null, default);
        Assert.Equal(PairingExchangeStatus.Succeeded, secondExchange.Status);

        var memberCreated = await svc.CreatePairingTokenAsync(TestUsers.FriendId, "https://music.example.com", "10.0.0.3", null, default);
        Assert.Equal(PairingTokenCreateStatus.Succeeded, memberCreated.Status);

        var demoCreated = await svc.CreatePairingTokenAsync(WellKnownUsers.DemoId, "https://music.example.com", "10.0.0.4", null, default);
        Assert.Equal(PairingTokenCreateStatus.UserUnavailable, demoCreated.Status);
    }

    [Fact]
    public async Task QuickConnect_full_approval_flow_stores_hashes_and_rejects_replay()
    {
        var (svc, ctx) = MakeService();

        var init = await svc.InitiateQuickConnectAsync("192.168.1.50", "Mobile", default);
        Assert.Equal(QuickConnectInitiateStatus.Succeeded, init.Status);
        Assert.NotNull(init.Code);
        Assert.Matches(@"^\d{6}$", init.Code!);
        Assert.False(string.IsNullOrWhiteSpace(init.Secret));

        await using (var db = ctx())
        {
            var stored = await db.QuickConnectRequests.SingleAsync();
            Assert.Equal(AuthService.Sha256(init.Code!), stored.CodeHash);
            Assert.Equal(AuthService.Sha256(init.Secret!), stored.SecretHash);
            Assert.Equal(QuickConnectStatus.Pending, stored.Status);
        }

        // Poll before approval returns Pending without session.
        var pending = await svc.PollQuickConnectAsync(init.Secret!, "192.168.1.50", "Mobile", default);
        Assert.Equal(QuickConnectPollStatus.Pending, pending.Status);
        Assert.Null(pending.Session);

        // Approve using formatted code (with space/dash) from member account.
        var formattedCode = $"{init.Code![..3]}-{init.Code![3..]}";
        var decision = await svc.RespondQuickConnectAsync(TestUsers.FriendId, formattedCode, approve: true, default);
        Assert.Equal(QuickConnectDecisionStatus.Approved, decision.Status);

        // Re-approving an already approved code fails.
        var duplicateDecision = await svc.RespondQuickConnectAsync(TestUsers.FriendId, init.Code!, approve: true, default);
        Assert.Equal(QuickConnectDecisionStatus.InvalidOrExpired, duplicateDecision.Status);

        // Poll after approval creates a session and marks the request consumed.
        var approved = await svc.PollQuickConnectAsync(init.Secret!, "192.168.1.50", "Mobile", default);
        Assert.Equal(QuickConnectPollStatus.Approved, approved.Status);
        Assert.NotNull(approved.Session);
        Assert.Equal(TestUsers.FriendId, approved.Session!.UserId);

        // Polling again with the same secret must be rejected (single-use).
        var replay = await svc.PollQuickConnectAsync(init.Secret!, "192.168.1.50", "Mobile", default);
        Assert.Equal(QuickConnectPollStatus.InvalidOrExpired, replay.Status);
        Assert.Null(replay.Session);
    }

    [Fact]
    public async Task Signing_out_everywhere_ends_open_pairings()
    {
        var (svc, ctx) = MakeService();
        var first = await svc.CreatePairingTokenAsync(WellKnownUsers.OwnerId, "https://music.example.com", "192.168.1.20", "Desktop", default);
        var session = (await svc.ExchangePairingTokenAsync(first.RawToken!, null, "192.168.1.21", "Mobile", default)).Session!;
        var open = await svc.CreatePairingTokenAsync(WellKnownUsers.OwnerId, "https://music.example.com", "192.168.1.20", "Desktop", default);
        var code = await svc.InitiateQuickConnectAsync("192.168.1.22", "Mobile", default);
        await svc.RespondQuickConnectAsync(WellKnownUsers.OwnerId, code.Code!, approve: true, default);

        await svc.RevokeAsync(session.Id, allForUser: true, default);

        Assert.Equal(PairingExchangeStatus.InvalidOrExpired,
            (await svc.ExchangePairingTokenAsync(open.RawToken!, null, "192.168.1.21", "Mobile", default)).Status);
        Assert.Equal(QuickConnectPollStatus.InvalidOrExpired,
            (await svc.PollQuickConnectAsync(code.Secret!, "192.168.1.22", "Mobile", default)).Status);
        await using var db = ctx();
        Assert.False(await db.Sessions.AnyAsync(s => s.RevokedAtUtc == null));
    }

    [Fact]
    public async Task QuickConnect_deny_and_expiry_never_create_sessions()
    {
        var (svc, ctx) = MakeService();

        var deniedInit = await svc.InitiateQuickConnectAsync("192.168.1.51", "Mobile", default);
        var denyDecision = await svc.RespondQuickConnectAsync(WellKnownUsers.OwnerId, deniedInit.Code!, approve: false, default);
        Assert.Equal(QuickConnectDecisionStatus.Denied, denyDecision.Status);

        var deniedPoll = await svc.PollQuickConnectAsync(deniedInit.Secret!, "192.168.1.51", "Mobile", default);
        Assert.Equal(QuickConnectPollStatus.Denied, deniedPoll.Status);
        Assert.Null(deniedPoll.Session);

        var expiredInit = await svc.InitiateQuickConnectAsync("192.168.1.52", "Mobile", default);
        await using (var db = ctx())
        {
            var req = await db.QuickConnectRequests.SingleAsync(r => r.CodeHash == AuthService.Sha256(expiredInit.Code!));
            req.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }

        var expiredApprove = await svc.RespondQuickConnectAsync(WellKnownUsers.OwnerId, expiredInit.Code!, approve: true, default);
        Assert.Equal(QuickConnectDecisionStatus.InvalidOrExpired, expiredApprove.Status);

        var expiredPoll = await svc.PollQuickConnectAsync(expiredInit.Secret!, "192.168.1.52", "Mobile", default);
        Assert.Equal(QuickConnectPollStatus.InvalidOrExpired, expiredPoll.Status);

        await using var verifyDb = ctx();
        Assert.Empty(await verifyDb.Sessions.ToListAsync());
    }

    [Fact]
    public async Task QuickConnect_limits_initiates_per_ip_polls_per_code_and_approvals_per_account()
    {
        var (svc, _) = MakeService(options =>
        {
            options.QuickConnectInitiateLimitPerIpPerWindow = 2;
            options.QuickConnectApproveLimitPerWindow = 2;
            options.QuickConnectPollLimitPerIpPerWindow = 2;
        });

        // Per-IP initiate limit
        Assert.Equal(QuickConnectInitiateStatus.Succeeded, (await svc.InitiateQuickConnectAsync("10.0.0.10", null, default)).Status);
        var second = await svc.InitiateQuickConnectAsync("10.0.0.10", null, default);
        Assert.Equal(QuickConnectInitiateStatus.Succeeded, second.Status);
        var third = await svc.InitiateQuickConnectAsync("10.0.0.10", null, default);
        Assert.Equal(QuickConnectInitiateStatus.RateLimited, third.Status);
        Assert.True(third.RetryAfterSeconds > 0);

        // Per-code poll limit: another phone behind the same address still gets its answer.
        Assert.Equal(QuickConnectPollStatus.Pending, (await svc.PollQuickConnectAsync(second.Secret!, "10.0.0.20", null, default)).Status);
        Assert.Equal(QuickConnectPollStatus.Pending, (await svc.PollQuickConnectAsync(second.Secret!, "10.0.0.20", null, default)).Status);
        var thirdPoll = await svc.PollQuickConnectAsync(second.Secret!, "10.0.0.20", null, default);
        Assert.Equal(QuickConnectPollStatus.RateLimited, thirdPoll.Status);
        var otherPhone = await svc.InitiateQuickConnectAsync("10.0.0.11", null, default);
        Assert.Equal(QuickConnectPollStatus.Pending, (await svc.PollQuickConnectAsync(otherPhone.Secret!, "10.0.0.20", null, default)).Status);

        // Per-account approval limit
        Assert.Equal(QuickConnectDecisionStatus.InvalidOrExpired, (await svc.RespondQuickConnectAsync(WellKnownUsers.OwnerId, "000000", true, default)).Status);
        Assert.Equal(QuickConnectDecisionStatus.InvalidOrExpired, (await svc.RespondQuickConnectAsync(WellKnownUsers.OwnerId, "000001", true, default)).Status);
        var rateLimitedApprove = await svc.RespondQuickConnectAsync(WellKnownUsers.OwnerId, second.Code!, true, default);
        Assert.Equal(QuickConnectDecisionStatus.RateLimited, rateLimitedApprove.Status);
    }

    private static (AuthService Service, Func<MusicHoarderDbContext> ContextFactory) MakeService(
        Action<AuthOptions>? configure = null)
    {
        var dbName = $"pairing-tests-{Guid.NewGuid():N}";
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(dbName).Options;
        var serviceOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(dbName).Options;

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
                    Id = TestUsers.FriendId,
                    Email = "member@example.com",
                    EmailNormalized = User.Normalize("member@example.com"),
                    DisplayName = "Member",
                    Role = UserRole.Member,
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

        var authOptions = new AuthOptions
        {
            OwnerEmail = "owner@example.com",
            DemoUserEmail = "demo@example.com",
            PairingTokenTtlMinutes = 5,
            QuickConnectTtlMinutes = 5,
            SessionLifetimeDays = 30,
        };
        configure?.Invoke(authOptions);

        var auth = new AuthService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new ConsoleMagicLinkSender(NullLogger<ConsoleMagicLinkSender>.Instance),
            new TestHostEnvironment("Development"),
            new TestOptionsMonitor<AuthOptions>(authOptions),
            NullLogger<AuthService>.Instance);

        return (auth, () => new MusicHoarderDbContext(options));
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
