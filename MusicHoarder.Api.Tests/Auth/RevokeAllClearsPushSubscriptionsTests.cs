using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Auth;

public class RevokeAllClearsPushSubscriptionsTests
{
    [Fact]
    public async Task Signing_out_everywhere_removes_that_accounts_push_subscriptions_and_app_devices_only()
    {
        var (svc, ctx) = MakeService();
        var now = DateTime.UtcNow;
        var session = new Session
        {
            Id = Guid.NewGuid(),
            UserId = WellKnownUsers.OwnerId,
            IssuedAtUtc = now,
            ExpiresAtUtc = now.AddDays(30),
        };

        await using (var seed = ctx())
        {
            seed.Sessions.Add(session);
            seed.WebPushSubscriptions.AddRange(
                NewSub(WellKnownUsers.OwnerId, "https://push.example.com/owner-1"),
                NewSub(WellKnownUsers.OwnerId, "https://push.example.com/owner-2"),
                NewSub(WellKnownUsers.DemoId, "https://push.example.com/demo-1"));
            seed.ApnsDevices.AddRange(
                NewDevice(WellKnownUsers.OwnerId, new string('a', 64)),
                NewDevice(WellKnownUsers.DemoId, new string('b', 64)));
            await seed.SaveChangesAsync();
        }

        await svc.RevokeAsync(session.Id, allForUser: true, default);

        await using var db = ctx();
        var remaining = await db.WebPushSubscriptions.IgnoreQueryFilters().ToListAsync();
        var kept = Assert.Single(remaining);
        Assert.Equal(WellKnownUsers.DemoId, kept.UserId);
        var device = Assert.Single(await db.ApnsDevices.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(WellKnownUsers.DemoId, device.UserId);
    }

    private static ApnsDevice NewDevice(Guid userId, string token) => new()
    {
        UserId = userId,
        Token = token,
        CreatedAtUtc = DateTime.UtcNow,
    };

    private static WebPushSubscription NewSub(Guid userId, string endpoint) => new()
    {
        UserId = userId,
        Endpoint = endpoint,
        P256dh = "p256dh-dummy",
        Auth = "auth-dummy",
        CreatedAtUtc = DateTime.UtcNow,
    };

    private static (IAuthService Service, Func<MusicHoarderDbContext> CreateCtx) MakeService()
    {
        var (auth, options) = TestAuthService.Create(o =>
        {
            o.OwnerEmail = "owner@example.com";
            o.DemoUserEmail = "demo@example.com";
            o.MagicLinkTtlMinutes = 15;
            o.SessionLifetimeDays = 30;
        });
        return (auth, () => new MusicHoarderDbContext(options));
    }
}
