using CsCheck;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Auth;

public class AuthServicePropertyTests
{
    private const string Email = "me@example.com";
    private const int WindowMinutes = 15;

    [Fact]
    [Trait("Regression", "b5781595")]
    public Task An_account_is_sent_at_most_its_limit_of_sign_in_emails_per_window_and_the_last_one_stays_valid() =>
        Gen.Select(Gen.Int[1, 5], Gen.OneOf(2, 10, 14, 16, 40).Array[0, 6], Gen.Int[1, 8])
            .SampleAsync(async (limit, earlierMinutesAgo, requests) =>
            {
                var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
                var now = DateTime.UtcNow;
                await using (var seed = new MusicHoarderDbContext(options))
                {
                    seed.Users.Add(new User
                    {
                        Id = WellKnownUsers.OwnerId,
                        Email = Email,
                        EmailNormalized = User.Normalize(Email),
                        Role = UserRole.Admin,
                        CreatedAtUtc = now,
                    });
                    seed.MagicLinkTokens.AddRange(earlierMinutesAgo.Select((minutes, i) => new MagicLinkToken
                    {
                        Id = Guid.NewGuid(),
                        UserId = WellKnownUsers.OwnerId,
                        TokenHash = [(byte)i],
                        IssuedAtUtc = now.AddMinutes(-minutes),
                        ExpiresAtUtc = now.AddMinutes(15 - minutes),
                    }));
                    await seed.SaveChangesAsync();
                }
                var auth = Service(options, limit);

                var sent = 0;
                for (var i = 0; i < requests; i++)
                    if (await auth.RequestLinkAsync(Email, "http://app", null, null, null, default) is not null)
                        sent++;

                var inWindow = earlierMinutesAgo.Count(minutes => minutes < WindowMinutes);
                Assert.Equal(Math.Clamp(limit - inWindow, 0, requests), sent);
                await using var db = new MusicHoarderDbContext(options);
                var newest = await db.MagicLinkTokens.OrderByDescending(t => t.IssuedAtUtc).FirstAsync();
                Assert.True(newest.IsConsumable(DateTime.UtcNow));
            });

    private static AuthService Service(DbContextOptions<MusicHoarderDbContext> options, int limit)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => new MusicHoarderDbContext(options));
        return new AuthService(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new ConsoleMagicLinkSender(NullLogger<ConsoleMagicLinkSender>.Instance),
            new DevelopmentHost(),
            new FixedOptions(new AuthOptions
            {
                OwnerEmail = Email,
                DemoUserEmail = "demo@example.com",
                MagicLinkTtlMinutes = 15,
                MagicLinkLimitPerWindow = limit,
                MagicLinkLimitWindowMinutes = WindowMinutes,
            }),
            NullLogger<AuthService>.Instance);
    }

    private sealed class DevelopmentHost : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "MusicHoarder.Api.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private sealed class FixedOptions(AuthOptions value) : IOptionsMonitor<AuthOptions>
    {
        public AuthOptions CurrentValue { get; } = value;
        public AuthOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<AuthOptions, string?> listener) => null;
    }

    private enum Ended { No, Revoked, Expired }

    private static readonly Gen<(int IssuedMinutes, Ended Ended)> ExistingSession =
        Gen.Select(Gen.Int[-600, 600], Gen.Enum<Ended>());

    [Fact]
    [Trait("Regression", "#801")]
    public void A_demo_login_leaves_at_most_the_limit_of_live_demo_sessions_keeping_its_own_and_the_newest()
    {
        Gen.Select(Gen.Int[1, 6], ExistingSession.Array[0, 12])
            .Sample((limit, existing) =>
            {
                var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString())
                    .Options;
                var now = DateTime.UtcNow;
                var ownerSession = new Session { Id = Guid.NewGuid(), UserId = WellKnownUsers.OwnerId, IssuedAtUtc = now, ExpiresAtUtc = now.AddDays(1) };
                var seeded = existing.Select(e => new Session
                {
                    Id = Guid.NewGuid(),
                    UserId = WellKnownUsers.DemoId,
                    IssuedAtUtc = now.AddMinutes(e.IssuedMinutes),
                    ExpiresAtUtc = e.Ended == Ended.Expired ? now.AddMinutes(-1) : now.AddDays(1),
                    RevokedAtUtc = e.Ended == Ended.Revoked ? now : null,
                }).ToList();
                using (var seed = new MusicHoarderDbContext(options))
                {
                    seed.Users.Add(new User
                    {
                        Id = WellKnownUsers.DemoId,
                        Email = "demo@example.com",
                        EmailNormalized = User.Normalize("demo@example.com"),
                        DisplayName = "Demo",
                        Role = UserRole.Demo,
                        CreatedAtUtc = now,
                    });
                    seed.Sessions.Add(ownerSession);
                    seed.Sessions.AddRange(seeded);
                    seed.SaveChanges();
                }

                var created = DemoService(options, limit).StartDemoSessionAsync(null, null, default).GetAwaiter().GetResult()!;

                using var db = new MusicHoarderDbContext(options);
                var demo = db.Sessions.Where(s => s.UserId == WellKnownUsers.DemoId).ToList();
                Assert.Contains(created.Id, demo.Select(s => s.Id));
                Assert.True(demo.Count <= limit, $"{demo.Count} demo sessions under a limit of {limit}");
                Assert.All(demo, s => Assert.True(s.RevokedAtUtc is null && s.ExpiresAtUtc > now, "an ended demo session was kept"));
                Assert.Contains(ownerSession.Id, db.Sessions.Select(s => s.Id));

                var keptIds = demo.Select(s => s.Id).ToHashSet();
                var liveBefore = seeded.Where(s => s.RevokedAtUtc is null && s.ExpiresAtUtc > now).ToList();
                var kept = liveBefore.Where(s => keptIds.Contains(s.Id)).ToList();
                var dropped = liveBefore.Where(s => !keptIds.Contains(s.Id)).ToList();
                if (kept.Count > 0 && dropped.Count > 0)
                    Assert.True(dropped.Max(s => s.IssuedAtUtc) <= kept.Min(s => s.IssuedAtUtc), "a newer live session was dropped before an older one");
            });
    }

    [Fact]
    [Trait("Regression", "d98d766f")]
    public Task Signing_out_everywhere_removes_exactly_that_accounts_push_subscriptions() =>
        Gen.Select(Gen.Bool, Gen.Int[0, 4], Gen.Int[0, 4], Gen.Bool)
            .SampleAsync(async (ownersSession, ownerPushes, demoPushes, allForUser) =>
            {
                var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
                var now = DateTime.UtcNow;
                var signingOut = ownersSession ? WellKnownUsers.OwnerId : WellKnownUsers.DemoId;
                var session = new Session { Id = Guid.NewGuid(), UserId = signingOut, IssuedAtUtc = now, ExpiresAtUtc = now.AddDays(1) };
                await using (var seed = new MusicHoarderDbContext(options))
                {
                    seed.Sessions.Add(session);
                    seed.WebPushSubscriptions.AddRange(
                        Enumerable.Range(0, ownerPushes).Select(i => Push(WellKnownUsers.OwnerId, $"owner-{i}"))
                            .Concat(Enumerable.Range(0, demoPushes).Select(i => Push(WellKnownUsers.DemoId, $"demo-{i}"))));
                    await seed.SaveChangesAsync();
                }

                await DemoService(options, 1).RevokeAsync(session.Id, allForUser, default);

                await using var db = new MusicHoarderDbContext(options);
                var left = await db.WebPushSubscriptions.IgnoreQueryFilters().ToListAsync();
                int Expected(Guid user, int had) => allForUser && user == signingOut ? 0 : had;
                Assert.Equal(Expected(WellKnownUsers.OwnerId, ownerPushes), left.Count(p => p.UserId == WellKnownUsers.OwnerId));
                Assert.Equal(Expected(WellKnownUsers.DemoId, demoPushes), left.Count(p => p.UserId == WellKnownUsers.DemoId));
            });

    private static WebPushSubscription Push(Guid userId, string name) => new()
    {
        UserId = userId,
        Endpoint = $"https://push.example.com/{name}",
        P256dh = "p256dh",
        Auth = "auth",
        CreatedAtUtc = DateTime.UtcNow,
    };

    private static AuthService DemoService(DbContextOptions<MusicHoarderDbContext> options, int limit)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => new MusicHoarderDbContext(options));
        return new AuthService(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new ConsoleMagicLinkSender(NullLogger<ConsoleMagicLinkSender>.Instance),
            new DevelopmentHost(),
            new FixedOptions(new AuthOptions { DemoUserEmail = "demo@example.com", DemoSessionLimit = limit }),
            NullLogger<AuthService>.Instance);
    }
}
