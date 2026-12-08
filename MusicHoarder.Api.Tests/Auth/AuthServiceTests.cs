using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Auth;

public class AuthServiceTests
{
    [Fact]
    public async Task RequestLink_unknown_email_returns_null_no_token_written()
    {
        var (svc, ctx) = MakeService();
        var result = await svc.RequestLinkAsync("nobody@nowhere", "http://app", null, null, null, default);

        Assert.Null(result);
        await using var db = ctx();
        Assert.Empty(await db.MagicLinkTokens.ToListAsync());
    }

    [Fact]
    public async Task RequestLink_owner_creates_single_use_token_and_returns_dev_url()
    {
        var (svc, ctx) = MakeService(seedOwnerEmail: "me@example.com");
        var result = await svc.RequestLinkAsync("me@example.com", "http://app", null, "1.1.1.1", "ua", default);

        Assert.NotNull(result);
        Assert.NotNull(result!.DevMagicLinkUrl);
        Assert.Contains("/auth/callback?token=", result.DevMagicLinkUrl);

        await using var db = ctx();
        var tokens = await db.MagicLinkTokens.ToListAsync();
        var token = Assert.Single(tokens);
        Assert.Null(token.ConsumedAtUtc);
        Assert.True(token.ExpiresAtUtc > DateTime.UtcNow);
    }

    [Fact]
    public async Task RequestLink_app_client_appends_handoff_params()
    {
        var (svc, _) = MakeService(seedOwnerEmail: "me@example.com");
        var result = await svc.RequestLinkAsync("me@example.com", "http://app", "app", null, null, default);

        Assert.NotNull(result?.DevMagicLinkUrl);
        Assert.Contains("&client=app", result!.DevMagicLinkUrl);
        Assert.Contains($"&url={Uri.EscapeDataString("http://app")}", result.DevMagicLinkUrl);
    }

    [Fact]
    public async Task RequestLink_twice_invalidates_first_token()
    {
        var (svc, ctx) = MakeService(seedOwnerEmail: "me@example.com");

        await svc.RequestLinkAsync("me@example.com", "http://app", null, null, null, default);
        await svc.RequestLinkAsync("me@example.com", "http://app", null, null, null, default);

        await using var db = ctx();
        var tokens = await db.MagicLinkTokens.OrderBy(t => t.IssuedAtUtc).ToListAsync();
        Assert.Equal(2, tokens.Count);
        // First one was marked consumed at request time so the new one is the only valid one.
        Assert.NotNull(tokens[0].ConsumedAtUtc);
        Assert.Null(tokens[1].ConsumedAtUtc);
    }

    [Fact]
    public async Task RequestLink_over_the_limit_sends_nothing_and_keeps_the_last_link_valid()
    {
        var (svc, ctx) = MakeService(seedOwnerEmail: "me@example.com");

        // The default limit is 5 emails per 15 minutes.
        for (var i = 0; i < 5; i++)
            Assert.NotNull(await svc.RequestLinkAsync("me@example.com", "http://app", null, null, null, default));
        var blocked = await svc.RequestLinkAsync("me@example.com", "http://app", null, null, null, default);

        // The same answer as an unknown address, so the limit reveals nothing.
        Assert.Null(blocked);
        await using var db = ctx();
        var tokens = await db.MagicLinkTokens.OrderBy(t => t.IssuedAtUtc).ToListAsync();
        Assert.Equal(5, tokens.Count);
        Assert.Null(tokens[^1].ConsumedAtUtc);
    }

    [Fact]
    public async Task RequestLink_limit_only_counts_links_sent_within_the_window()
    {
        var (svc, ctx) = MakeService(seedOwnerEmail: "me@example.com");
        await using (var db = ctx())
        {
            for (var i = 0; i < 5; i++)
            {
                db.MagicLinkTokens.Add(new MagicLinkToken
                {
                    Id = Guid.NewGuid(),
                    UserId = WellKnownUsers.OwnerId,
                    TokenHash = [(byte)i],
                    IssuedAtUtc = DateTime.UtcNow.AddMinutes(-20),
                    ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5),
                });
            }
            await db.SaveChangesAsync();
        }

        Assert.NotNull(await svc.RequestLinkAsync("me@example.com", "http://app", null, null, null, default));
    }

    [Fact]
    public async Task Consume_valid_token_creates_session()
    {
        var (svc, ctx) = MakeService(seedOwnerEmail: "me@example.com");
        var requestResult = await svc.RequestLinkAsync("me@example.com", "http://app", null, null, null, default);
        Assert.NotNull(requestResult);
        var rawToken = new Uri(requestResult!.DevMagicLinkUrl!).Query
            .TrimStart('?')
            .Split('=')[1];

        var session = await svc.ConsumeLinkAsync(Uri.UnescapeDataString(rawToken), null, null, default);
        Assert.NotNull(session);

        await using var db = ctx();
        var stored = await db.Sessions.FirstAsync();
        Assert.Equal(WellKnownUsers.OwnerId, stored.UserId);
        Assert.Null(stored.RevokedAtUtc);
        Assert.True(stored.ExpiresAtUtc > DateTime.UtcNow);
    }

    [Fact]
    public async Task Consume_reused_token_returns_null()
    {
        var (svc, _) = MakeService(seedOwnerEmail: "me@example.com");
        var result = await svc.RequestLinkAsync("me@example.com", "http://app", null, null, null, default);
        var rawToken = Uri.UnescapeDataString(new Uri(result!.DevMagicLinkUrl!).Query.TrimStart('?').Split('=')[1]);

        var first = await svc.ConsumeLinkAsync(rawToken, null, null, default);
        Assert.NotNull(first);

        var second = await svc.ConsumeLinkAsync(rawToken, null, null, default);
        Assert.Null(second);
    }

    [Fact]
    public async Task Consume_concurrent_requests_mint_only_one_session()
    {
        var barrier = new BarrierBeforeSave(participants: 2);
        var (svc, ctx) = MakeService(seedOwnerEmail: "me@example.com", interceptor: barrier);
        var now = DateTime.UtcNow;
        var rawToken = AuthService.GenerateRawToken();
        await using (var seed = ctx())
        {
            seed.MagicLinkTokens.Add(new MagicLinkToken
            {
                Id = Guid.NewGuid(),
                UserId = WellKnownUsers.OwnerId,
                TokenHash = AuthService.Sha256(rawToken),
                IssuedAtUtc = now,
                ExpiresAtUtc = now.AddMinutes(15),
            });
            await seed.SaveChangesAsync();
        }

        var sessions = await Task.WhenAll(
            svc.ConsumeLinkAsync(rawToken, "1.1.1.1", "ua-1", default),
            svc.ConsumeLinkAsync(rawToken, "2.2.2.2", "ua-2", default));

        var winner = Assert.Single(sessions, s => s is not null);
        Assert.Single(sessions, s => s is null);
        Assert.Equal(WellKnownUsers.OwnerId, winner!.UserId);
    }

    [PostgresFact]
    public async Task Consume_concurrent_requests_mint_only_one_session_on_postgres()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var now = DateTime.UtcNow;
        var rawToken = AuthService.GenerateRawToken();
        await using (var seed = database.NewContext())
        {
            seed.MagicLinkTokens.Add(new MagicLinkToken
            {
                Id = Guid.NewGuid(),
                UserId = WellKnownUsers.OwnerId,
                TokenHash = AuthService.Sha256(rawToken),
                IssuedAtUtc = now,
                ExpiresAtUtc = now.AddMinutes(15),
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
            svc.ConsumeLinkAsync(rawToken, "1.1.1.1", "ua-1", default),
            svc.ConsumeLinkAsync(rawToken, "2.2.2.2", "ua-2", default));

        var winner = Assert.Single(sessions, s => s is not null);
        Assert.Single(sessions, s => s is null);

        await using var after = database.NewContext();
        var stored = Assert.Single(await after.Sessions.ToListAsync());
        Assert.Equal(winner!.Id, stored.Id);
        Assert.NotNull((await after.MagicLinkTokens.SingleAsync()).ConsumedAtUtc);
    }

    [Fact]
    public async Task StartDemoSession_creates_session_for_demo_user()
    {
        var (svc, ctx) = MakeService();
        var session = await svc.StartDemoSessionAsync(null, null, default);

        Assert.NotNull(session);
        await using var db = ctx();
        var stored = await db.Sessions.FirstAsync();
        Assert.Equal(WellKnownUsers.DemoId, stored.UserId);
    }

    [Fact]
    public async Task StartDemoSession_keeps_only_the_newest_demo_sessions()
    {
        var (svc, ctx) = MakeService(demoSessionLimit: 3);
        var minted = new List<Session>();
        for (var i = 0; i < 5; i++)
            minted.Add((await svc.StartDemoSessionAsync(null, null, default))!);

        await using var db = ctx();
        var stored = await db.Sessions.Select(s => s.Id).ToListAsync();
        Assert.Equal(minted.Skip(2).Select(s => s.Id).Order(), stored.Order());
        Assert.Null(await svc.ResolveSessionAsync(minted[0].Id, default));
        Assert.NotNull(await svc.ResolveSessionAsync(minted[4].Id, default));
    }

    [Fact]
    public async Task StartDemoSession_never_drops_the_session_it_just_made()
    {
        var (svc, ctx) = MakeService(demoSessionLimit: 1);
        var first = await svc.StartDemoSessionAsync(null, null, default);
        await using (var db = ctx())
        {
            // Later than anything a new session is stamped with, so it outranks the new one.
            (await db.Sessions.FirstAsync(s => s.Id == first!.Id)).IssuedAtUtc = DateTime.UtcNow.AddMinutes(5);
            await db.SaveChangesAsync();
        }

        var second = await svc.StartDemoSessionAsync(null, null, default);

        await using var after = ctx();
        Assert.Equal(second!.Id, (await after.Sessions.SingleAsync()).Id);
    }

    [Fact]
    public async Task StartDemoSession_stops_a_dropped_session_that_was_just_used()
    {
        var (svc, _) = MakeService(demoSessionLimit: 1);
        var first = await svc.StartDemoSessionAsync(null, null, default);
        Assert.NotNull(await svc.ResolveSessionAsync(first!.Id, default));

        await svc.StartDemoSessionAsync(null, null, default);

        Assert.Null(await svc.ResolveSessionAsync(first.Id, default));
    }

    [Fact]
    public async Task StartDemoSession_drops_ended_demo_sessions_and_leaves_other_accounts_alone()
    {
        var (svc, ctx) = MakeService(seedOwnerEmail: "me@example.com", demoSessionLimit: 3);
        var link = await svc.RequestLinkAsync("me@example.com", "http://app", null, null, null, default);
        var rawToken = Uri.UnescapeDataString(new Uri(link!.DevMagicLinkUrl!).Query.TrimStart('?').Split('=')[1]);
        var owner = await svc.ConsumeLinkAsync(rawToken, null, null, default);
        await svc.RevokeAsync(owner!.Id, allForUser: false, default);

        var loggedOut = await svc.StartDemoSessionAsync(null, null, default);
        await svc.RevokeAsync(loggedOut!.Id, allForUser: false, default);
        var expired = await svc.StartDemoSessionAsync(null, null, default);
        await using (var db = ctx())
        {
            (await db.Sessions.FirstAsync(s => s.Id == expired!.Id)).ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        var live = await svc.StartDemoSessionAsync(null, null, default);

        await using var after = ctx();
        var stored = await after.Sessions.Select(s => s.Id).ToListAsync();
        Assert.Equal(new[] { owner.Id, live!.Id }.Order(), stored.Order());
    }

    [PostgresFact]
    public async Task Revoke_all_still_ends_the_sessions_left_when_others_vanish_mid_save()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var now = DateTime.UtcNow;
        var sessions = Enumerable.Range(0, 14).Select(i => new Session
        {
            Id = Guid.NewGuid(),
            UserId = WellKnownUsers.OwnerId,
            IssuedAtUtc = now.AddMinutes(-i),
            ExpiresAtUtc = now.AddDays(30),
        }).ToList();
        await using (var seed = database.NewContext())
        {
            seed.Sessions.AddRange(sessions);
            await seed.SaveChangesAsync();
        }

        // What a demo login's trim does to a sign-out that has already loaded the rows: twelve of
        // them are gone by the time it saves.
        var vanish = new RunOnceBeforeSave(async () =>
        {
            await using var other = database.NewContext();
            var gone = sessions.Take(12).Select(s => s.Id).ToList();
            await other.Sessions.Where(s => gone.Contains(s.Id)).ExecuteDeleteAsync();
        });
        var services = new ServiceCollection();
        services.AddScoped(_ => database.NewContext(null, vanish));
        var svc = new AuthService(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new ConsoleMagicLinkSender(NullLogger<ConsoleMagicLinkSender>.Instance),
            new TestHostEnvironment("Development"),
            new TestOptionsMonitor<AuthOptions>(new AuthOptions()),
            NullLogger<AuthService>.Instance);

        await svc.RevokeAsync(sessions[13].Id, allForUser: true, default);

        await using var after = database.NewContext();
        var left = await after.Sessions.Where(s => s.UserId == WellKnownUsers.OwnerId).ToListAsync();
        Assert.Equal(2, left.Count);
        Assert.All(left, s => Assert.NotNull(s.RevokedAtUtc));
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

    [Fact]
    public async Task Revoke_invalidates_session()
    {
        var (svc, ctx) = MakeService();
        var session = await svc.StartDemoSessionAsync(null, null, default);
        Assert.NotNull(session);

        await svc.RevokeAsync(session!.Id, allForUser: false, default);

        await using var db = ctx();
        var stored = await db.Sessions.FirstAsync();
        Assert.NotNull(stored.RevokedAtUtc);
    }

    [Fact]
    public async Task Revoke_all_for_demo_only_revokes_the_target_session()
    {
        var (svc, ctx) = MakeService();
        var demoSessionA = await svc.StartDemoSessionAsync(null, null, default);
        var demoSessionB = await svc.StartDemoSessionAsync(null, null, default);
        Assert.NotNull(demoSessionA);
        Assert.NotNull(demoSessionB);

        // Warm the session cache for both concurrent demo visitors.
        Assert.NotNull(await svc.ResolveSessionAsync(demoSessionA!.Id, default));
        Assert.NotNull(await svc.ResolveSessionAsync(demoSessionB!.Id, default));

        await svc.RevokeAsync(demoSessionA.Id, allForUser: true, default);

        Assert.Null(await svc.ResolveSessionAsync(demoSessionA.Id, default));
        Assert.NotNull(await svc.ResolveSessionAsync(demoSessionB.Id, default));

        await using var db = ctx();
        var storedA = await db.Sessions.FirstAsync(s => s.Id == demoSessionA.Id);
        var storedB = await db.Sessions.FirstAsync(s => s.Id == demoSessionB.Id);
        Assert.NotNull(storedA.RevokedAtUtc);
        Assert.Null(storedB.RevokedAtUtc);
    }

    // -- helpers --

    private static (IAuthService Service, Func<MusicHoarderDbContext> CreateCtx) MakeService(
        string? seedOwnerEmail = null,
        int demoSessionLimit = 500,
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

        // Seed Owner + Demo rows (HasData fires for relational providers only; InMemory needs an
        // explicit seed).
        using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Users.AddRange(
                new User
                {
                    Id = WellKnownUsers.OwnerId,
                    Email = seedOwnerEmail ?? "owner@example.com",
                    EmailNormalized = User.Normalize(seedOwnerEmail ?? "owner@example.com"),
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
        var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

        var sender = new ConsoleMagicLinkSender(NullLogger<ConsoleMagicLinkSender>.Instance);
        var auth = new AuthService(
            scopeFactory,
            sender,
            new TestHostEnvironment("Development"),
            new TestOptionsMonitor<AuthOptions>(new AuthOptions
            {
                OwnerEmail = seedOwnerEmail ?? "owner@example.com",
                DemoUserEmail = "demo@example.com",
                MagicLinkTtlMinutes = 15,
                SessionLifetimeDays = 30,
                DemoSessionLimit = demoSessionLimit,
            }),
            NullLogger<AuthService>.Instance);

        MusicHoarderDbContext CreateCtx() => new(options);
        return (auth, CreateCtx);
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public TestHostEnvironment(string env) => EnvironmentName = env;
        public string EnvironmentName { get; set; }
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
