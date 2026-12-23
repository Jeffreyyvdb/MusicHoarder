using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Artists;
using MusicHoarder.Api.Notifications;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Chat;

namespace MusicHoarder.Api.Tests.Notifications;

/// <summary>
/// The one way a notification leaves the server: to the browsers and the apps of its account, with
/// one rule for what a delivery's outcome does to its target.
/// </summary>
public class PushDispatcherTests
{
    private static readonly Guid Alice = TestUsers.FriendId;
    private static readonly Guid Bob = TestUsers.SecondFriendId;
    private static readonly Guid Conversation = new("11111111-2222-4333-8444-555555555555");

    private static PushNotification Chat(Guid userId) =>
        new("chat", userId, "Owner", "Listen to this", $"/chats/{Conversation}", $"chat-{Conversation:N}", TimeSpan.FromDays(2), Urgent: true)
        {
            Badge = 3,
            ConversationId = Conversation,
            MessageId = 42,
        };

    private static PushNotification Release(Guid userId) =>
        new("release", userId, "New from Daft Punk", "Discovery (album)", "/library?artist=Daft%20Punk", "release-daft punk-discovery", TimeSpan.FromDays(3), Urgent: false);

    [Fact]
    public async Task A_notification_reaches_every_browser_and_app_of_its_account_and_no_other()
    {
        var options = TestChat.NewOptions();
        await SeedAsync(options,
            TestPush.Subscription(Alice, "https://fcm.googleapis.com/fcm/send/laptop"),
            TestPush.Device(Alice, TestPush.Token('a'), ApnsEnvironment.Development),
            TestPush.Subscription(Bob, "https://fcm.googleapis.com/fcm/send/bob"),
            TestPush.Device(Bob, TestPush.Token('b')));
        var web = new RecordingWebSender();
        var apns = new RecordingApnsSender();

        PushDispatchResult result;
        await using (var db = TestChat.Db(options))
            result = await TestPush.Dispatcher(db, web, apns).SendAsync(Chat(Alice), CancellationToken.None);

        Assert.Equal(new PushDispatchResult(Targets: 2, Delivered: 2), result);
        Assert.Equal("https://fcm.googleapis.com/fcm/send/laptop", Assert.Single(web.Sent).Endpoint);
        var toApp = Assert.Single(apns.Sent);
        Assert.Equal((TestPush.Token('a'), ApnsEnvironment.Development), (toApp.Token, toApp.Environment));
        Assert.Equal(Chat(Alice), toApp.Notification);
    }

    [Fact]
    public async Task A_browser_gets_the_fields_its_service_worker_reads()
    {
        var options = TestChat.NewOptions();
        await SeedAsync(options, TestPush.Subscription(Alice, "https://fcm.googleapis.com/fcm/send/laptop"));
        var web = new RecordingWebSender();

        await using (var db = TestChat.Db(options))
        {
            var dispatcher = TestPush.Dispatcher(db, web);
            await dispatcher.SendAsync(Chat(Alice), CancellationToken.None);
            await dispatcher.SendAsync(Release(Alice), CancellationToken.None);
        }

        var chat = web.Sent[0].Message;
        Assert.Equal(
            $$"""{"type":"chat","userId":"{{Alice}}","title":"Owner","body":"Listen to this","url":"/chats/{{Conversation}}","tag":"chat-{{Conversation:N}}","badge":3,"conversationId":"{{Conversation}}","messageId":42}""",
            Wire(chat));
        Assert.Equal(WebPushTopic.For("c", Conversation), chat.Topic);
        Assert.True(chat.Urgent);
        Assert.Equal(TimeSpan.FromDays(2), chat.TimeToLive);

        var release = web.Sent[1].Message;
        Assert.Equal(
            $$"""{"type":"release","userId":"{{Alice}}","title":"New from Daft Punk","body":"Discovery (album)","url":"/library?artist=Daft%20Punk","tag":"release-daft punk-discovery"}""",
            Wire(release));
        Assert.Null(release.Topic);
        Assert.False(release.Urgent);
    }

    [Fact]
    public async Task A_delivery_is_stamped_and_what_a_push_service_calls_gone_is_deleted()
    {
        var options = TestChat.NewOptions();
        var stale = TestPush.Device(Alice, TestPush.Token('a'));
        stale.FailureCount = 7;
        await SeedAsync(options,
            stale,
            TestPush.Device(Alice, TestPush.Token('b')),
            TestPush.Subscription(Alice, "https://fcm.googleapis.com/fcm/send/gone"));
        var web = new RecordingWebSender { Gone = { "https://fcm.googleapis.com/fcm/send/gone" } };
        var apns = new RecordingApnsSender { Answers = { [TestPush.Token('b')] = new(PushOutcome.Gone, ApnsEnvironment.Production) } };

        PushDispatchResult result;
        await using (var db = TestChat.Db(options))
            result = await TestPush.Dispatcher(db, web, apns).SendAsync(Chat(Alice), CancellationToken.None);

        Assert.Equal(new PushDispatchResult(Targets: 3, Delivered: 1), result);
        await using var check = TestChat.Db(options);
        Assert.Empty(await check.WebPushSubscriptions.IgnoreQueryFilters().ToListAsync());
        var live = Assert.Single(await check.ApnsDevices.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(TestPush.Token('a'), live.Token);
        Assert.Equal(0, live.FailureCount);
        Assert.NotNull(live.LastDeliveredAtUtc);
    }

    [Fact]
    public async Task A_token_apns_took_on_its_other_service_is_remembered_there()
    {
        var options = TestChat.NewOptions();
        await SeedAsync(options, TestPush.Device(Alice, TestPush.Token('a'), ApnsEnvironment.Production));
        var apns = new RecordingApnsSender { Answers = { [TestPush.Token('a')] = new(PushOutcome.Delivered, ApnsEnvironment.Development) } };

        await using (var db = TestChat.Db(options))
            await TestPush.Dispatcher(db, apns: apns).SendAsync(Chat(Alice), CancellationToken.None);

        await using var check = TestChat.Db(options);
        Assert.Equal(ApnsEnvironment.Development, (await check.ApnsDevices.IgnoreQueryFilters().SingleAsync()).Environment);
    }

    [Fact]
    public async Task A_target_that_keeps_failing_is_dropped_at_the_cap_and_not_before()
    {
        var options = TestChat.NewOptions();
        var nearlyOut = TestPush.Device(Alice, TestPush.Token('a'));
        nearlyOut.FailureCount = PushDispatcher.MaxConsecutiveFailures - 1;
        var subscription = TestPush.Subscription(Alice, "https://fcm.googleapis.com/fcm/send/flaky");
        await SeedAsync(options, nearlyOut, subscription);
        var web = new RecordingWebSender { Failing = { subscription.Endpoint } };
        var apns = new RecordingApnsSender { Answers = { [TestPush.Token('a')] = new(PushOutcome.Failed, ApnsEnvironment.Production) } };

        await using (var db = TestChat.Db(options))
            await TestPush.Dispatcher(db, web, apns).SendAsync(Chat(Alice), CancellationToken.None);

        await using var check = TestChat.Db(options);
        Assert.Empty(await check.ApnsDevices.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(1, (await check.WebPushSubscriptions.IgnoreQueryFilters().SingleAsync()).FailureCount);
    }

    [Fact]
    public async Task Without_an_apns_key_the_apps_are_left_alone_rather_than_counted_as_failing()
    {
        var options = TestChat.NewOptions();
        await SeedAsync(options,
            TestPush.Device(Alice, TestPush.Token('a')),
            TestPush.Subscription(Bob, "https://fcm.googleapis.com/fcm/send/bob"));
        var apns = new RecordingApnsSender();

        await using (var db = TestChat.Db(options))
        {
            var dispatcher = TestPush.Dispatcher(db, apns: apns, apnsConfigured: false);
            Assert.Equal(default, await dispatcher.SendAsync(Chat(Alice), CancellationToken.None));
            Assert.Equal([Bob], await dispatcher.ReachableInBrowsersAsync([Alice, Bob], CancellationToken.None));
        }

        Assert.Empty(apns.Sent);
        await using var check = TestChat.Db(options);
        Assert.Equal(0, (await check.ApnsDevices.IgnoreQueryFilters().SingleAsync()).FailureCount);
    }

    [Fact]
    public async Task An_account_is_reachable_in_browsers_only_through_a_browser()
    {
        var options = TestChat.NewOptions();
        await SeedAsync(options,
            TestPush.Device(Alice, TestPush.Token('a')),
            TestPush.Subscription(Bob, "https://fcm.googleapis.com/fcm/send/bob"));

        await using var db = TestChat.Db(options);
        var reachable = await TestPush.Dispatcher(db).ReachableInBrowsersAsync([Alice, Bob, TestUsers.OwnerId], CancellationToken.None);

        Assert.Equal([Bob], reachable);
    }

    [Fact]
    public async Task A_notification_for_browsers_only_stays_out_of_the_app()
    {
        var options = TestChat.NewOptions();
        await SeedAsync(options,
            TestPush.Device(Alice, TestPush.Token('a')),
            TestPush.Subscription(Alice, "https://fcm.googleapis.com/fcm/send/laptop"));
        var web = new RecordingWebSender();
        var apns = new RecordingApnsSender();

        await using var db = TestChat.Db(options);
        var result = await TestPush.Dispatcher(db, web, apns)
            .SendAsync(Chat(Alice) with { BrowsersOnly = true }, CancellationToken.None);

        Assert.Equal(new PushDispatchResult(Targets: 1, Delivered: 1), result);
        Assert.Single(web.Sent);
        Assert.Empty(apns.Sent);
    }

    [Fact]
    public async Task The_app_says_a_release_is_out_and_only_browsers_say_it_is_downloading()
    {
        var options = TestChat.NewOptions();
        await SeedAsync(options,
            TestPush.Device(Alice, TestPush.Token('a')),
            TestPush.Subscription(Alice, "https://fcm.googleapis.com/fcm/send/laptop"));
        var web = new RecordingWebSender();
        var apns = new RecordingApnsSender();

        await using var db = TestChat.Db(options);
        await new ArtistReleaseNotifier(TestPush.Dispatcher(db, web, apns)).NotifyAsync(
            new NewReleaseNotice(Alice, "Daft Punk", "Discovery", ArtistReleaseKinds.Album, TracksQueued: 14, Queued: true),
            CancellationToken.None);

        var toBrowser = Assert.IsType<WebPushPayload>(Assert.Single(web.Sent).Message.Payload);
        Assert.Equal("Discovery (album) — downloading 14 tracks", toBrowser.Body);
        Assert.Equal("Discovery (album)", Assert.Single(apns.Sent).Notification.Body);
    }

    [Fact]
    public async Task With_notifications_switched_off_nothing_is_sent_to_anyone()
    {
        var options = TestChat.NewOptions();
        await SeedAsync(options,
            TestPush.Device(Alice, TestPush.Token('a')),
            TestPush.Subscription(Alice, "https://fcm.googleapis.com/fcm/send/laptop"));
        var web = new RecordingWebSender();
        var apns = new RecordingApnsSender();

        await using var db = TestChat.Db(options);
        var dispatcher = TestPush.Dispatcher(db, web, apns, enabled: false);

        Assert.Equal(default, await dispatcher.SendAsync(Chat(Alice), CancellationToken.None));
        Assert.Empty(await dispatcher.ReachableInBrowsersAsync([Alice], CancellationToken.None));
        Assert.Empty(web.Sent);
        Assert.Empty(apns.Sent);
    }

    [Fact]
    public async Task Dispatch_caps_targets_per_user_even_if_extra_rows_exist()
    {
        var options = TestChat.NewOptions();
        var rows = new List<object>();
        for (var i = 0; i < PushDispatcher.MaxSubscriptionsPerUser + 5; i++)
            rows.Add(TestPush.Subscription(Alice, $"https://fcm.googleapis.com/fcm/send/sub-{i:D2}"));
        for (var i = 0; i < PushDispatcher.MaxDevicesPerUser + 5; i++)
            rows.Add(TestPush.Device(Alice, i.ToString("x64")));
        await SeedAsync(options, rows.ToArray());

        var web = new RecordingWebSender();
        var apns = new RecordingApnsSender();

        PushDispatchResult result;
        await using (var db = TestChat.Db(options))
            result = await TestPush.Dispatcher(db, web, apns).SendAsync(Chat(Alice), CancellationToken.None);

        Assert.Equal(PushDispatcher.MaxSubscriptionsPerUser, web.Sent.Count);
        Assert.Equal(PushDispatcher.MaxDevicesPerUser, apns.Sent.Count);
        Assert.Equal(new PushDispatchResult(
            Targets: PushDispatcher.MaxSubscriptionsPerUser + PushDispatcher.MaxDevicesPerUser,
            Delivered: PushDispatcher.MaxSubscriptionsPerUser + PushDispatcher.MaxDevicesPerUser), result);
    }

    private static string Wire(WebPushMessage message) =>
        JsonSerializer.Serialize(message.Payload, message.Payload.GetType(), new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static async Task SeedAsync(DbContextOptions<MusicHoarderDbContext> options, params object[] rows)
    {
        await using var db = TestChat.Db(options);
        db.AddRange(rows);
        await db.SaveChangesAsync();
    }
}
