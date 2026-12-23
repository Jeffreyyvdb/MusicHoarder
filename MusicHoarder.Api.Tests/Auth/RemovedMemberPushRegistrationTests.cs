using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.Middleware;
using MusicHoarder.Api.Chat;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Notifications;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Artwork;
using MusicHoarder.Api.Tests.Chat;
using MusicHoarder.Api.Tests.Notifications;

namespace MusicHoarder.Api.Tests.Auth;

/// <summary>
/// Removing a member ends every session, so it must also end the notifications those signed-in
/// browsers and phones receive: a chat message's text must not reach them any more, neither one that
/// was waiting to be pushed nor one sent after the member is let back in on a new sign-in.
/// </summary>
public sealed class RemovedMemberPushRegistrationTests
{
    private const string OldBrowser = "https://fcm.googleapis.com/fcm/send/old-browser";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removing_a_member_stops_chat_previews_to_their_signed_out_devices(bool memberReturns)
    {
        var (options, conversationId) = await SeedAsync();
        var messageId = await SendAsync(options, conversationId, "private text");
        await RemoveMemberAsync(options);

        if (memberReturns)
        {
            await ReturnThroughNewInviteAsync(options);
            messageId = await SendAsync(options, conversationId, "private text after return");
        }

        var (web, apns) = await DeliverAsync(options, messageId);

        Assert.Empty(web.Sent);
        Assert.Empty(apns.Sent);
    }

    private static async Task<(DbContextOptions<MusicHoarderDbContext>, Guid)> SeedAsync()
    {
        var options = TestChat.NewOptions();
        await using (var seed = TestChat.Db(options))
        {
            seed.Users.AddRange(
                TestChat.UserRow(TestUsers.OwnerId, "owner@test.local", UserRole.Admin, "Owner"),
                TestChat.UserRow(TestUsers.FriendId, "friend@test.local", UserRole.Member, "Friend"));
            seed.WebPushSubscriptions.Add(TestPush.Subscription(TestUsers.FriendId, OldBrowser));
            seed.ApnsDevices.Add(TestPush.Device(TestUsers.FriendId, TestPush.Token('a')));
            await seed.SaveChangesAsync();
        }

        await using var db = TestChat.Db(options);
        var started = await TestChat.Service(db).StartAsync(TestCurrentUserAccessor.OwnerUser, TestUsers.FriendId, default);
        return (options, started.Value!.Id);
    }

    private static async Task RemoveMemberAsync(DbContextOptions<MusicHoarderDbContext> options)
    {
        await using var db = TestChat.Db(options);
        var owner = new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser);
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Delete;
        context.Request.Path = $"/api/people/{TestUsers.FriendId}";
        var middleware = new RequireAuthMiddleware(async _ =>
        {
            var result = await FriendsEndpoints.RemoveFriend(
                TestUsers.FriendId, db, owner, new NoOpAuthService(), CancellationToken.None);
            Assert.Equal(StatusCodes.Status204NoContent, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        });
        await middleware.InvokeAsync(context, owner);
        await using var check = TestChat.Db(options);
        Assert.True((await check.Users.SingleAsync(u => u.Id == TestUsers.FriendId)).IsDisabled);
    }

    /// <summary>The admin invites the same email again and the member accepts on a new sign-in.</summary>
    private static async Task ReturnThroughNewInviteAsync(DbContextOptions<MusicHoarderDbContext> options)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => TestChat.Db(options));
        await using var provider = services.BuildServiceProvider();
        var auth = new AuthService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new ConsoleMagicLinkSender(NullLogger<ConsoleMagicLinkSender>.Instance),
            new TestHostEnvironment(),
            new TestOptionsMonitor<AuthOptions>(new AuthOptions
            {
                OwnerEmail = "owner@test.local",
                DemoUserEmail = "demo@test.local",
            }),
            NullLogger<AuthService>.Instance);
        var invite = await auth.CreateOrRotateInviteAsync(TestUsers.OwnerId, "friend@test.local", default);
        var session = await auth.AcceptInviteAsync(invite!.RawToken, null, null, default);
        Assert.Equal(TestUsers.FriendId, session!.UserId);
    }

    private static async Task<long> SendAsync(DbContextOptions<MusicHoarderDbContext> options, Guid conversationId, string text)
    {
        await using var db = TestChat.Db(options);
        var sent = await TestChat.Service(db).SendAsync(
            TestCurrentUserAccessor.OwnerUser, conversationId, new SendChatMessageRequest(text, null, null, null), default);
        return sent.Value!.Id;
    }

    private static async Task<(RecordingWebSender, RecordingApnsSender)> DeliverAsync(
        DbContextOptions<MusicHoarderDbContext> options, long messageId)
    {
        var web = new RecordingWebSender();
        var apns = new RecordingApnsSender();
        var services = new ServiceCollection();
        services.AddScoped(_ => TestChat.Db(options));
        services.AddScoped<IPushDispatcher>(sp =>
            TestPush.Dispatcher(sp.GetRequiredService<MusicHoarderDbContext>(), web, apns));
        await using var provider = services.BuildServiceProvider();
        await new ChatPushService(
            new ChatNotificationQueue(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Options.Options.Create(new WebPushOptions()),
            TimeProvider.System,
            NullLogger<ChatPushService>.Instance).DeliverAsync(messageId, default);
        return (web, apns);
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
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
