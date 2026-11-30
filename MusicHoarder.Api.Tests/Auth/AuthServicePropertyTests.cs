using CsCheck;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private sealed class FixedOptions(AuthOptions value) : IOptionsMonitor<AuthOptions>
    {
        public AuthOptions CurrentValue { get; } = value;
        public AuthOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<AuthOptions, string?> listener) => null;
    }
}
