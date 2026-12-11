using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Notifications;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Chat;
using MusicHoarder.Api.Tests.Notifications;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>
/// A browser's or phone's registration only stands for an account that is still signed in there
/// and that asked for it: one that lands after "sign out everywhere", or after the page switched
/// to another account, is not kept.
/// </summary>
public class PushRegistrationRaceTests
{
    private const string BundleId = "com.musichoarder.app";
    private const string Endpoint = "https://fcm.googleapis.com/fcm/send/phone";
    private static CurrentUser Owner => TestCurrentUserAccessor.OwnerUser;
    private static CurrentUser Friend => TestCurrentUserAccessor.FriendUser;

    [Fact]
    public async Task A_device_registered_on_a_session_revoked_meanwhile_is_taken_back()
    {
        var options = TestChat.NewOptions();
        var session = await AddSessionAsync(options, Owner.Id, revoked: true);

        var outcome = await RouteHarness.SendAsync(
            Owner, "POST", "/api/push/devices", Services(options), Device(), session);

        Assert.Equal(StatusCodes.Status401Unauthorized, outcome.Status);
        await using var check = TestChat.Db(options);
        Assert.Empty(await check.ApnsDevices.ToListAsync());
    }

    [Fact]
    public async Task A_subscription_saved_on_a_session_revoked_meanwhile_is_taken_back()
    {
        var options = TestChat.NewOptions();
        var session = await AddSessionAsync(options, Owner.Id, revoked: true);

        var outcome = await RouteHarness.SendAsync(
            Owner, "POST", "/api/push/subscriptions", Services(options), Subscription(), session);

        Assert.Equal(StatusCodes.Status401Unauthorized, outcome.Status);
        await using var check = TestChat.Db(options);
        Assert.Empty(await check.WebPushSubscriptions.ToListAsync());
    }

    [Fact]
    public async Task A_revoked_session_refreshing_a_row_it_did_not_write_leaves_that_row_alone()
    {
        var options = TestChat.NewOptions();
        var live = await AddSessionAsync(options, Owner.Id, revoked: false);
        var revoked = await AddSessionAsync(options, Owner.Id, revoked: true);
        // The same phone signed in again and registered on its new session.
        await RouteHarness.SendAsync(Owner, "POST", "/api/push/devices", Services(options), Device(), live);

        var stale = await RouteHarness.SendAsync(
            Owner, "POST", "/api/push/devices", Services(options), Device(), revoked);

        Assert.Equal(StatusCodes.Status401Unauthorized, stale.Status);
        await using var check = TestChat.Db(options);
        Assert.Equal(Owner.Id, (await check.ApnsDevices.SingleAsync()).UserId);
    }

    [Fact]
    public async Task A_registration_on_a_live_session_is_kept()
    {
        var options = TestChat.NewOptions();
        var session = await AddSessionAsync(options, Owner.Id, revoked: false);

        var device = await RouteHarness.SendAsync(
            Owner, "POST", "/api/push/devices", Services(options), Device(), session);
        var subscription = await RouteHarness.SendAsync(
            Owner, "POST", "/api/push/subscriptions", Services(options), Subscription(), session);

        Assert.Equal(StatusCodes.Status204NoContent, device.Status);
        Assert.Equal(StatusCodes.Status204NoContent, subscription.Status);
        await using var check = TestChat.Db(options);
        Assert.Equal(Owner.Id, (await check.ApnsDevices.SingleAsync()).UserId);
        Assert.Equal(Owner.Id, (await check.WebPushSubscriptions.SingleAsync()).UserId);
    }

    [Fact]
    public async Task A_registration_meant_for_the_account_signed_in_before_a_switch_is_refused()
    {
        var options = TestChat.NewOptions();

        // The page asked on Friend's behalf; the cookie now names Owner.
        var device = await RouteHarness.SendAsync(
            Owner, "POST", "/api/push/devices", Services(options), Device() with { UserId = Friend.Id });
        var subscription = await RouteHarness.SendAsync(
            Owner, "POST", "/api/push/subscriptions", Services(options), Subscription() with { UserId = Friend.Id });

        Assert.Equal((StatusCodes.Status409Conflict, "account_changed"), (device.Status, device.Error));
        Assert.Equal((StatusCodes.Status409Conflict, "account_changed"), (subscription.Status, subscription.Error));
        await using var check = TestChat.Db(options);
        Assert.Empty(await check.ApnsDevices.ToListAsync());
        Assert.Empty(await check.WebPushSubscriptions.ToListAsync());
    }

    [Fact]
    public async Task A_registration_that_names_the_signed_in_account_is_saved()
    {
        var options = TestChat.NewOptions();

        var device = await RouteHarness.SendAsync(
            Owner, "POST", "/api/push/devices", Services(options), Device() with { UserId = Owner.Id });

        Assert.Equal(StatusCodes.Status204NoContent, device.Status);
    }

    private static PushEndpoints.RegisterDeviceRequest Device() =>
        new(TestPush.Token('a'), "production", BundleId);

    private static PushEndpoints.SubscribeRequest Subscription() =>
        new(Endpoint, new PushEndpoints.PushKeys(TestPush.ValidP256dh(), TestPush.ValidAuth()));

    private static async Task<Guid> AddSessionAsync(DbContextOptions<MusicHoarderDbContext> options, Guid userId, bool revoked)
    {
        var nowUtc = DateTime.UtcNow;
        var session = new Session
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            IssuedAtUtc = nowUtc,
            ExpiresAtUtc = nowUtc.AddDays(30),
            RevokedAtUtc = revoked ? nowUtc : null,
        };
        await using var db = TestChat.Db(options);
        db.Sessions.Add(session);
        await db.SaveChangesAsync();
        return session.Id;
    }

    private static Action<IServiceCollection> Services(DbContextOptions<MusicHoarderDbContext> options) => services =>
    {
        services.AddSingleton(_ => TestChat.Db(options));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new WebPushOptions()));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(TestPush.Apns(true)));
    };
}
