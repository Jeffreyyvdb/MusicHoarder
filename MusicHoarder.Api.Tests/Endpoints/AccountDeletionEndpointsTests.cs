using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Notifications;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Chat;
using MusicHoarder.Api.Tests.Notifications;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>
/// Asking for your own account to be deleted: who may, what it records, who hears of it, and that it
/// can be taken back. Nothing here deletes anything.
/// </summary>
public class AccountDeletionEndpointsTests
{
    private const string Path = "/api/auth/deletion-request";
    private static readonly DateTime Earlier = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
    private static CurrentUser Admin => TestCurrentUserAccessor.OwnerUser;
    private static CurrentUser Alice => TestChat.Member(TestUsers.FriendId, "Alice");
    private static CurrentUser Bob => TestChat.Member(TestUsers.SecondFriendId, "Bob");

    [Fact]
    public async Task A_member_asks_from_the_app_and_every_administrator_hears_of_it()
    {
        var options = await SeedAsync(Row(Admin), Row(Alice), Row(Bob));
        var web = new RecordingWebSender();

        var outcome = await SendAsync(options, Alice, "POST", web);

        Assert.Equal(StatusCodes.Status200OK, outcome.Status);
        Assert.NotNull(await RequestedAtAsync(options, Alice));
        Assert.Null(await RequestedAtAsync(options, Bob));
        var (endpoint, message) = Assert.Single(web.Sent);
        Assert.Equal(EndpointOf(Admin), endpoint);
        Assert.Equal($"/settings?tab=people&person={Alice.Id}", Assert.IsType<WebPushPayload>(message.Payload).Url);
    }

    [Fact]
    public async Task Asking_again_keeps_the_first_date_and_tells_nobody_twice()
    {
        var options = await SeedAsync(Row(Admin), Row(Alice, requested: Earlier));
        var web = new RecordingWebSender();

        await SendAsync(options, Alice, "POST", web);

        Assert.Equal(Earlier, await RequestedAtAsync(options, Alice));
        Assert.Empty(web.Sent);
    }

    [Fact]
    public async Task A_request_can_be_taken_back()
    {
        var options = await SeedAsync(Row(Admin), Row(Alice, requested: Earlier));

        await SendAsync(options, Alice, "DELETE");

        Assert.Null(await RequestedAtAsync(options, Alice));
    }

    [Fact]
    public async Task The_only_administrator_is_refused_and_told_so_beforehand()
    {
        var options = await SeedAsync(Row(Admin), Row(Alice));

        var state = await SendAsync(options, Admin, "GET");
        var asked = await SendAsync(options, Admin, "POST");

        Assert.True(state.Body!.Value.GetProperty("onlyAdmin").GetBoolean());
        Assert.Equal((StatusCodes.Status409Conflict, "only_admin"), (asked.Status, asked.Error));
        Assert.Null(await RequestedAtAsync(options, Admin));
    }

    [Theory]
    [InlineData(false, false, StatusCodes.Status200OK)]
    [InlineData(true, false, StatusCodes.Status409Conflict)]
    [InlineData(false, true, StatusCodes.Status409Conflict)]
    public async Task An_administrator_may_ask_while_another_one_stays(bool otherDisabled, bool otherLeaving, int expected)
    {
        var other = Row(Bob, disabled: otherDisabled, requested: otherLeaving ? Earlier : null);
        other.Role = UserRole.Admin;
        var options = await SeedAsync(Row(Admin), other);

        Assert.Equal(expected, (await SendAsync(options, Admin, "POST")).Status);
    }

    [Fact]
    public async Task The_shared_demo_account_cannot_be_asked_away()
    {
        var demo = new CurrentUser(TestUsers.DemoId, "demo@test.local", UserRole.Demo, "Demo");
        var options = await SeedAsync(Row(Admin), Row(demo));

        Assert.Equal(StatusCodes.Status403Forbidden, (await SendAsync(options, demo, "POST")).Status);
        Assert.Equal(StatusCodes.Status403Forbidden, (await SendAsync(options, demo, "GET")).Status);
        Assert.Null(await RequestedAtAsync(options, demo));
    }

    private static User Row(CurrentUser user, bool disabled = false, DateTime? requested = null)
    {
        var row = TestChat.UserRow(user.Id, user.Email, user.Role, user.DisplayName, disabled);
        row.DeletionRequestedAtUtc = requested;
        return row;
    }

    private static string EndpointOf(CurrentUser user) => $"https://fcm.googleapis.com/fcm/send/{user.Id:N}";

    private static async Task<DbContextOptions<MusicHoarderDbContext>> SeedAsync(params User[] users)
    {
        var options = TestChat.NewOptions();
        await using var db = TestChat.Db(options);
        db.Users.AddRange(users);
        db.AddRange(users.Select(u => TestPush.Subscription(u.Id, $"https://fcm.googleapis.com/fcm/send/{u.Id:N}")));
        await db.SaveChangesAsync();
        return options;
    }

    private static async Task<DateTime?> RequestedAtAsync(DbContextOptions<MusicHoarderDbContext> options, CurrentUser user)
    {
        await using var db = TestChat.Db(options);
        return (await db.Users.SingleAsync(u => u.Id == user.Id)).DeletionRequestedAtUtc;
    }

    private static Task<RouteOutcome> SendAsync(
        DbContextOptions<MusicHoarderDbContext> options, CurrentUser caller, string method, RecordingWebSender? web = null) =>
        RouteHarness.SendAsync(caller, method, Path, services =>
        {
            services.AddSingleton(_ => TestChat.Db(options));
            services.AddSingleton<IPushDispatcher>(sp =>
                TestPush.Dispatcher(sp.GetRequiredService<MusicHoarderDbContext>(), web));
        });
}
