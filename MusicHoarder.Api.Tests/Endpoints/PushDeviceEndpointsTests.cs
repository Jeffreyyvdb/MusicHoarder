using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Notifications;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Chat;
using MusicHoarder.Api.Tests.Notifications;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>
/// The iPhone app's side of <c>/api/push</c>: what the server tells it, how its device token is
/// kept per account, and that the test notification reaches it like any other.
/// </summary>
public class PushDeviceEndpointsTests
{
    private const string BundleId = "com.musichoarder.app";
    private static CurrentUser Owner => TestCurrentUserAccessor.OwnerUser;
    private static CurrentUser Friend => TestCurrentUserAccessor.FriendUser;

    [Fact]
    public async Task The_config_names_the_app_the_server_can_push_to()
    {
        var options = TestChat.NewOptions();

        var configured = await RouteHarness.SendAsync(Owner, "GET", "/api/push/config", Services(options));
        var withoutKey = await RouteHarness.SendAsync(Owner, "GET", "/api/push/config", Services(options, apns: false));
        var switchedOff = await RouteHarness.SendAsync(Owner, "GET", "/api/push/config", Services(options, enabled: false));

        Assert.Equal(BundleId, configured.Body!.Value.GetProperty("apns").GetProperty("bundleId").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, withoutKey.Body!.Value.GetProperty("apns").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, switchedOff.Body!.Value.GetProperty("apns").ValueKind);
    }

    [Fact]
    public async Task The_config_reports_eligible_app_alert_categories_in_folders_mode()
    {
        var options = TestChat.NewOptions();
        var secondAdmin = new CurrentUser(Guid.NewGuid(), "admin2@example.com", UserRole.Admin, "Second Admin");
        var downloader = new CurrentUser(
            Guid.NewGuid(), "dl@example.com", UserRole.Member, "Downloader", Capability.DownloadMusic);
        await SeedUsersAsync(options, secondAdmin, downloader, Friend);

        var owner = await RouteHarness.SendAsync(Owner, "GET", "/api/push/config", Services(options, storageMode: StorageMode.Folders));
        var admin = await RouteHarness.SendAsync(secondAdmin, "GET", "/api/push/config", Services(options, storageMode: StorageMode.Folders));
        var downloadMember = await RouteHarness.SendAsync(downloader, "GET", "/api/push/config", Services(options, storageMode: StorageMode.Folders));
        var member = await RouteHarness.SendAsync(Friend, "GET", "/api/push/config", Services(options, storageMode: StorageMode.Folders));

        Assert.Equal(["releases", "admin"], Categories(owner));
        Assert.Equal(["admin"], Categories(admin));
        Assert.Empty(Categories(downloadMember));
        Assert.Empty(Categories(member));
    }

    [Fact]
    public async Task The_config_reports_eligible_app_alert_categories_in_hosted_mode()
    {
        var options = TestChat.NewOptions();
        var secondAdmin = new CurrentUser(Guid.NewGuid(), "admin2@example.com", UserRole.Admin, "Second Admin");
        var downloader = new CurrentUser(
            Guid.NewGuid(), "dl@example.com", UserRole.Member, "Downloader", Capability.DownloadMusic);
        await SeedUsersAsync(options, secondAdmin, downloader, Friend);

        var owner = await RouteHarness.SendAsync(Owner, "GET", "/api/push/config", Services(options, storageMode: StorageMode.Hosted));
        var admin = await RouteHarness.SendAsync(secondAdmin, "GET", "/api/push/config", Services(options, storageMode: StorageMode.Hosted));
        var downloadMember = await RouteHarness.SendAsync(downloader, "GET", "/api/push/config", Services(options, storageMode: StorageMode.Hosted));
        var member = await RouteHarness.SendAsync(Friend, "GET", "/api/push/config", Services(options, storageMode: StorageMode.Hosted));

        Assert.Equal(["releases", "admin"], Categories(owner));
        Assert.Equal(["releases", "admin"], Categories(admin));
        Assert.Equal(["releases"], Categories(downloadMember));
        Assert.Empty(Categories(member));
    }

    [Fact]
    public async Task A_token_is_kept_once_per_account_however_often_the_app_reports_it()
    {
        var options = TestChat.NewOptions();
        var token = TestPush.Token('a');

        var first = await Register(options, Owner, token.ToUpperInvariant(), "production");
        await using (var db = TestChat.Db(options))
        {
            (await db.ApnsDevices.SingleAsync()).FailureCount = 9;
            await db.SaveChangesAsync();
        }
        var again = await Register(options, Owner, token, "development");
        await Register(options, Friend, token, "production");

        Assert.Equal(StatusCodes.Status204NoContent, first.Status);
        Assert.Equal(StatusCodes.Status204NoContent, again.Status);
        await using var check = TestChat.Db(options);
        var rows = await check.ApnsDevices.OrderBy(d => d.Id).ToListAsync();
        Assert.Equal([(Owner.Id, token), (Friend.Id, token)], rows.Select(d => (d.UserId, d.Token)));
        Assert.Equal(ApnsEnvironment.Development, rows[0].Environment);
        Assert.Equal(0, rows[0].FailureCount);
    }

    [Theory]
    [InlineData("abc123", "production")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz", "production")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "staging")]
    [InlineData(null, "production")]
    public async Task What_is_not_a_device_token_or_a_known_service_is_refused(string? token, string environment)
    {
        var options = TestChat.NewOptions();

        var outcome = await Register(options, Owner, token, environment);

        Assert.Equal(StatusCodes.Status400BadRequest, outcome.Status);
        Assert.Equal("invalid_device", outcome.Error);
        await using var check = TestChat.Db(options);
        Assert.Empty(await check.ApnsDevices.ToListAsync());
    }

    [Fact]
    public async Task A_token_longer_than_any_apns_hands_out_is_refused()
    {
        var options = TestChat.NewOptions();

        var outcome = await Register(options, Owner, new string('a', 201), "production");

        Assert.Equal(StatusCodes.Status400BadRequest, outcome.Status);
    }

    [Fact]
    public async Task A_server_that_cannot_reach_the_app_says_why_instead_of_keeping_the_token()
    {
        var options = TestChat.NewOptions();
        var body = new PushEndpoints.RegisterDeviceRequest(TestPush.Token('a'), "production", BundleId);

        var noKey = await RouteHarness.SendAsync(Owner, "POST", "/api/push/devices", Services(options, apns: false), body);
        var switchedOff = await RouteHarness.SendAsync(Owner, "POST", "/api/push/devices", Services(options, enabled: false), body);
        var otherApp = await RouteHarness.SendAsync(
            Owner, "POST", "/api/push/devices", Services(options), body with { BundleId = "com.example.fork" });

        Assert.Equal((StatusCodes.Status409Conflict, "apns_unavailable"), (noKey.Status, noKey.Error));
        Assert.Equal((StatusCodes.Status409Conflict, "push_disabled"), (switchedOff.Status, switchedOff.Error));
        Assert.Equal((StatusCodes.Status409Conflict, "apns_other_app"), (otherApp.Status, otherApp.Error));
        await using var check = TestChat.Db(options);
        Assert.Empty(await check.ApnsDevices.ToListAsync());
    }

    [Fact]
    public async Task Removing_a_token_forgets_it_for_the_caller_only()
    {
        var options = TestChat.NewOptions();
        var token = TestPush.Token('a');
        await Register(options, Owner, token, "production");
        await Register(options, Friend, token, "production");

        var outcome = await RouteHarness.SendAsync(
            Owner, "POST", "/api/push/devices/remove", Services(options), new PushEndpoints.RemoveDeviceRequest(token.ToUpperInvariant()));

        Assert.Equal(StatusCodes.Status204NoContent, outcome.Status);
        await using var check = TestChat.Db(options);
        Assert.Equal(Friend.Id, (await check.ApnsDevices.SingleAsync()).UserId);
    }

    [Fact]
    public async Task The_demo_account_registers_nothing()
    {
        var options = TestChat.NewOptions();

        var outcome = await Register(options, TestCurrentUserAccessor.DemoUser, TestPush.Token('a'), "production");

        Assert.True(outcome.Refused);
        await using var check = TestChat.Db(options);
        Assert.Empty(await check.ApnsDevices.ToListAsync());
    }

    [Fact]
    public async Task The_test_notification_goes_to_the_callers_apps_as_well_as_their_browsers()
    {
        var options = TestChat.NewOptions();
        await using (var seed = TestChat.Db(options))
        {
            seed.AddRange(
                TestPush.Subscription(Owner.Id, "https://fcm.googleapis.com/fcm/send/laptop"),
                TestPush.Device(Owner.Id, TestPush.Token('a')),
                TestPush.Device(Friend.Id, TestPush.Token('b')));
            await seed.SaveChangesAsync();
        }
        var apns = new RecordingApnsSender();

        var outcome = await RouteHarness.SendAsync(Owner, "POST", "/api/push/test", services =>
        {
            Services(options)(services);
            services.AddSingleton<IPushDispatcher>(sp =>
                TestPush.Dispatcher(sp.GetRequiredService<MusicHoarderDbContext>(), apns: apns));
        });

        Assert.Equal(StatusCodes.Status200OK, outcome.Status);
        Assert.Equal(2, outcome.Body!.Value.GetProperty("subscriptions").GetInt32());
        Assert.Equal(2, outcome.Body!.Value.GetProperty("delivered").GetInt32());
        var sent = Assert.Single(apns.Sent);
        Assert.Equal(TestPush.Token('a'), sent.Token);
        Assert.Equal(("test", "/overview"), (sent.Notification.Type, sent.Notification.Url));
        Assert.Equal(
            "You’ll hear from MusicHoarder here about account alerts and new releases from artists you follow on the web.",
            sent.Notification.Body);
    }

    [Fact]
    public async Task The_test_notification_app_body_matches_the_callers_eligible_categories()
    {
        var options = TestChat.NewOptions();
        var secondAdmin = new CurrentUser(Guid.NewGuid(), "admin2@example.com", UserRole.Admin, "Second Admin");
        var downloader = new CurrentUser(
            Guid.NewGuid(), "dl@example.com", UserRole.Member, "Downloader", Capability.DownloadMusic);
        await SeedUsersAsync(options, secondAdmin, downloader, Friend);
        await using (var seed = TestChat.Db(options))
        {
            seed.AddRange(
                TestPush.Device(secondAdmin.Id, TestPush.Token('a')),
                TestPush.Device(downloader.Id, TestPush.Token('b')),
                TestPush.Device(Friend.Id, TestPush.Token('c')));
            await seed.SaveChangesAsync();
        }

        async Task<string> SendAndCaptureAppBody(CurrentUser caller, StorageMode mode)
        {
            var apns = new RecordingApnsSender();
            var outcome = await RouteHarness.SendAsync(caller, "POST", "/api/push/test", services =>
            {
                Services(options, storageMode: mode)(services);
                services.AddSingleton<IPushDispatcher>(sp =>
                    TestPush.Dispatcher(sp.GetRequiredService<MusicHoarderDbContext>(), apns: apns));
            });
            Assert.Equal(StatusCodes.Status200OK, outcome.Status);
            return Assert.Single(apns.Sent).Notification.Body;
        }

        Assert.Equal(
            "You’ll hear from MusicHoarder here about account deletion requests and server alerts.",
            await SendAndCaptureAppBody(secondAdmin, StorageMode.Folders));
        Assert.Equal(
            "You’ll hear from MusicHoarder here about account alerts and new releases from artists you follow on the web.",
            await SendAndCaptureAppBody(secondAdmin, StorageMode.Hosted));
        Assert.Equal(
            "You’ll hear from MusicHoarder here when an artist you follow on the web releases something.",
            await SendAndCaptureAppBody(downloader, StorageMode.Hosted));
        Assert.Equal(
            "Notifications are on for this device.",
            await SendAndCaptureAppBody(downloader, StorageMode.Folders));
        Assert.Equal(
            "Notifications are on for this device.",
            await SendAndCaptureAppBody(Friend, StorageMode.Hosted));
    }

    [Fact]
    public async Task Web_push_subscriptions_are_capped_per_user_by_evicting_the_oldest()
    {
        var options = TestChat.NewOptions();
        var cap = PushDispatcher.MaxSubscriptionsPerUser;
        await Subscribe(options, Friend, "https://fcm.googleapis.com/fcm/send/friend");

        for (var i = 1; i <= cap + 5; i++)
        {
            var outcome = await Subscribe(options, Owner, $"https://fcm.googleapis.com/fcm/send/sub-{i:D2}");
            Assert.Equal(StatusCodes.Status204NoContent, outcome.Status);
        }

        // Re-registering an existing endpoint at the cap remains idempotent without evicting another row.
        var existingEndpoint = $"https://fcm.googleapis.com/fcm/send/sub-{cap + 5:D2}";
        var refresh = await Subscribe(options, Owner, existingEndpoint);
        Assert.Equal(StatusCodes.Status204NoContent, refresh.Status);

        await using var check = TestChat.Db(options);
        var ownerSubs = await check.WebPushSubscriptions.Where(s => s.UserId == Owner.Id).OrderBy(s => s.Id).ToListAsync();
        Assert.Equal(cap, ownerSubs.Count);
        Assert.DoesNotContain(ownerSubs, s => s.Endpoint == "https://fcm.googleapis.com/fcm/send/sub-01");
        Assert.Contains(ownerSubs, s => s.Endpoint == existingEndpoint);
        Assert.Single(await check.WebPushSubscriptions.Where(s => s.UserId == Friend.Id).ToListAsync());
    }

    [Fact]
    public async Task Refreshing_an_existing_web_push_subscription_at_the_cap_resets_failure_count_without_evicting_rows()
    {
        var options = TestChat.NewOptions();
        var cap = PushDispatcher.MaxSubscriptionsPerUser;

        for (var i = 1; i <= cap; i++)
        {
            var outcome = await Subscribe(options, Owner, $"https://fcm.googleapis.com/fcm/send/sub-{i:D2}");
            Assert.Equal(StatusCodes.Status204NoContent, outcome.Status);
        }

        var oldestEndpoint = "https://fcm.googleapis.com/fcm/send/sub-01";
        await using (var db = TestChat.Db(options))
        {
            var oldest = await db.WebPushSubscriptions.SingleAsync(s => s.UserId == Owner.Id && s.Endpoint == oldestEndpoint);
            oldest.FailureCount = 7;
            await db.SaveChangesAsync();
        }

        var refresh = await Subscribe(options, Owner, oldestEndpoint);
        Assert.Equal(StatusCodes.Status204NoContent, refresh.Status);

        await using var check = TestChat.Db(options);
        var ownerSubs = await check.WebPushSubscriptions.Where(s => s.UserId == Owner.Id).OrderBy(s => s.Id).ToListAsync();
        Assert.Equal(cap, ownerSubs.Count);
        for (var i = 1; i <= cap; i++)
            Assert.Contains(ownerSubs, s => s.Endpoint == $"https://fcm.googleapis.com/fcm/send/sub-{i:D2}");
        var refreshed = Assert.Single(ownerSubs, s => s.Endpoint == oldestEndpoint);
        Assert.Equal(0, refreshed.FailureCount);
    }

    [Fact]
    public async Task Apns_devices_are_capped_per_user_by_evicting_the_oldest()
    {
        var options = TestChat.NewOptions();
        var cap = PushDispatcher.MaxDevicesPerUser;
        await Register(options, Friend, DeviceToken(0), "production");

        for (var i = 1; i <= cap + 5; i++)
        {
            var outcome = await Register(options, Owner, DeviceToken(i), "production");
            Assert.Equal(StatusCodes.Status204NoContent, outcome.Status);
        }

        // Re-registering an existing token at the cap remains idempotent without evicting another row.
        var latestToken = DeviceToken(cap + 5);
        var refresh = await Register(options, Owner, latestToken, "development");
        Assert.Equal(StatusCodes.Status204NoContent, refresh.Status);

        await using var check = TestChat.Db(options);
        var ownerDevices = await check.ApnsDevices.Where(d => d.UserId == Owner.Id).OrderBy(d => d.Id).ToListAsync();
        Assert.Equal(cap, ownerDevices.Count);
        Assert.DoesNotContain(ownerDevices, d => d.Token == DeviceToken(1));
        Assert.Contains(ownerDevices, d => d.Token == latestToken && d.Environment == ApnsEnvironment.Development);
        Assert.Single(await check.ApnsDevices.Where(d => d.UserId == Friend.Id).ToListAsync());
    }

    [Theory]
    [InlineData("", "AAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("not-base64!!!", "AAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("AQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQE", "AAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("BAQEBAQEBAQEBAQEBAQE", "AAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("BAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "AAAA")]
    [InlineData("BAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "not-base64!!!")]
    [InlineData("BAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "")]
    public async Task Malformed_web_push_keys_are_refused_at_registration(string p256dh, string auth)
    {
        var options = TestChat.NewOptions();

        var outcome = await RouteHarness.SendAsync(
            Owner, "POST", "/api/push/subscriptions", Services(options),
            new PushEndpoints.SubscribeRequest("https://fcm.googleapis.com/fcm/send/bad-keys", new PushEndpoints.PushKeys(p256dh, auth)));

        Assert.Equal(StatusCodes.Status400BadRequest, outcome.Status);
        Assert.Equal("invalid_subscription", outcome.Error);
        await using var check = TestChat.Db(options);
        Assert.Empty(await check.WebPushSubscriptions.ToListAsync());
    }

    [Fact]
    public async Task Rapid_test_notifications_are_rate_limited_per_user()
    {
        var options = TestChat.NewOptions();
        using var limiter = new PushTestLimiter();
        Action<IServiceCollection> services = s =>
        {
            Services(options, limiter: limiter)(s);
            s.AddSingleton<IPushDispatcher>(sp => TestPush.Dispatcher(sp.GetRequiredService<MusicHoarderDbContext>()));
        };

        for (var i = 0; i < PushTestLimiter.PermitsPerMinute; i++)
        {
            var ok = await RouteHarness.SendAsync(Owner, "POST", "/api/push/test", services);
            Assert.Equal(StatusCodes.Status200OK, ok.Status);
        }

        var limited = await RouteHarness.SendAsync(Owner, "POST", "/api/push/test", services);
        Assert.Equal(StatusCodes.Status429TooManyRequests, limited.Status);
        Assert.Equal("push_test_rate_limited", limited.Error);

        // Another user has their own bucket and is unaffected.
        var otherUser = await RouteHarness.SendAsync(Friend, "POST", "/api/push/test", services);
        Assert.Equal(StatusCodes.Status200OK, otherUser.Status);
    }

    private static string DeviceToken(int index) => index.ToString("x64");

    private static Task<RouteOutcome> Subscribe(
        DbContextOptions<MusicHoarderDbContext> options, CurrentUser caller, string endpoint) =>
        RouteHarness.SendAsync(
            caller, "POST", "/api/push/subscriptions", Services(options),
            new PushEndpoints.SubscribeRequest(endpoint, new PushEndpoints.PushKeys(TestPush.ValidP256dh(), TestPush.ValidAuth())));

    private static Task<RouteOutcome> Register(
        DbContextOptions<MusicHoarderDbContext> options, CurrentUser caller, string? token, string environment) =>
        RouteHarness.SendAsync(
            caller, "POST", "/api/push/devices", Services(options),
            new PushEndpoints.RegisterDeviceRequest(token, environment, BundleId));

    private static string[] Categories(RouteOutcome outcome)
    {
        Assert.Equal(StatusCodes.Status200OK, outcome.Status);
        return outcome.Body!.Value
            .GetProperty("appAlertCategories")
            .EnumerateArray()
            .Select(item => item.GetString()!)
            .ToArray();
    }

    private static async Task SeedUsersAsync(
        DbContextOptions<MusicHoarderDbContext> options, params CurrentUser[] users)
    {
        await using var db = TestChat.Db(options);
        foreach (var user in users)
        {
            db.Users.Add(new User
            {
                Id = user.Id,
                Email = user.Email,
                DisplayName = user.DisplayName,
                Role = user.Role,
                Capabilities = user.Capabilities,
                CreatedAtUtc = DateTime.UtcNow,
            });
        }
        await db.SaveChangesAsync();
    }

    private static Action<IServiceCollection> Services(
        DbContextOptions<MusicHoarderDbContext> options,
        bool apns = true,
        bool enabled = true,
        PushTestLimiter? limiter = null,
        StorageMode storageMode = StorageMode.Folders) => services =>
    {
        services.AddSingleton(_ => TestChat.Db(options));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new WebPushOptions { Enabled = enabled }));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(TestPush.Apns(apns)));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { StorageMode = storageMode }));
        services.AddSingleton<IVapidKeyStore, NoVapidKeys>();
        if (limiter is not null)
            services.AddSingleton(limiter);
        else
            services.AddSingleton<PushTestLimiter>();
    };

    private sealed class NoVapidKeys : IVapidKeyStore
    {
        public Task<VapidIdentity?> GetAsync(CancellationToken ct) => Task.FromResult<VapidIdentity?>(null);
    }
}
