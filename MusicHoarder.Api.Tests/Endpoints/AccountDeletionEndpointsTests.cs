using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Notifications;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Chat;
using MusicHoarder.Api.Tests.Notifications;
using MusicHoarder.Api.Tests.Persistence;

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

    [Theory]
    [InlineData("POST")]
    [InlineData("DELETE")]
    public async Task A_page_still_showing_another_account_changes_nothing(string method)
    {
        var bobAsked = method == "DELETE" ? Earlier : (DateTime?)null;
        var options = await SeedAsync(Row(Admin), Row(Alice), Row(Bob, requested: bobAsked));

        var outcome = await SendAsync(options, Bob, method, shown: Alice);

        Assert.Equal((StatusCodes.Status409Conflict, "account_changed"), (outcome.Status, outcome.Error));
        Assert.Null(await RequestedAtAsync(options, Alice));
        Assert.Equal(bobAsked, await RequestedAtAsync(options, Bob));
    }

    [Fact]
    public async Task A_member_may_still_ask_when_the_only_administrator_is_leaving()
    {
        var options = await SeedAsync(Row(Admin, requested: Earlier), Row(Alice));

        Assert.Equal(StatusCodes.Status200OK, (await SendAsync(options, Alice, "POST")).Status);
    }

    [Fact]
    public async Task One_administrator_who_cannot_be_reached_does_not_keep_it_from_the_next()
    {
        var second = Row(Bob);
        second.Role = UserRole.Admin;
        var options = await SeedAsync(Row(Admin), second, Row(Alice));
        var (push, record) = UnreachablePush.New();

        var outcome = await RouteHarness.SendAsync(Alice, "POST", $"{Path}?account={Alice.Id}", services =>
        {
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton(_ => TestChat.Db(options));
            services.AddSingleton(push);
        });

        Assert.Equal(StatusCodes.Status200OK, outcome.Status);
        Assert.Equal(new[] { Admin.Id, Bob.Id }.Order(), record.Tried.Order());
    }

    [PostgresFact]
    public async Task Two_requests_at_once_set_one_date_and_tell_the_administrator_once()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await using (var seed = pg.NewContext())
        {
            seed.Users.AddRange(await seed.Users.AnyAsync(u => u.Id == Admin.Id) ? [Row(Alice)] : [Row(Admin), Row(Alice)]);
            await seed.SaveChangesAsync();
        }
        var (push, record) = UnreachablePush.New();

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            RouteHarness.SendAsync(Alice, "POST", $"{Path}?account={Alice.Id}", services =>
            {
                services.AddSingleton(TimeProvider.System);
                services.AddSingleton(_ => pg.NewContext());
                services.AddSingleton(push);
            }))));

        Assert.All(outcomes, o => Assert.Equal(StatusCodes.Status200OK, o.Status));
        Assert.Single(outcomes.Select(o => MicrosecondsOf(o.Body!.Value.GetProperty("requestedAtUtc").GetDateTime())).Distinct());
        Assert.Single(record.Tried);
    }

    /// <summary>PostgreSQL keeps microseconds, so the first answer can carry a digit more than the others.</summary>
    private static long MicrosecondsOf(DateTime time) => time.Ticks / TimeSpan.TicksPerMicrosecond;

    /// <summary>A push service that always fails, and records everyone it was asked to reach.</summary>
    public class UnreachablePush : DispatchProxy
    {
        private readonly ConcurrentQueue<Guid> _tried = new();
        public IReadOnlyCollection<Guid> Tried => _tried;

        public static (IPushDispatcher Push, UnreachablePush Record) New()
        {
            var push = DispatchProxy.Create<IPushDispatcher, UnreachablePush>();
            return (push, (UnreachablePush)(object)push);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            _tried.Enqueue(((PushNotification)args![0]!).UserId);
            throw new InvalidOperationException("push service down");
        }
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
        DbContextOptions<MusicHoarderDbContext> options, CurrentUser caller, string method, RecordingWebSender? web = null,
        CurrentUser? shown = null) =>
        RouteHarness.SendAsync(caller, method, method == "GET" ? Path : $"{Path}?account={(shown ?? caller).Id}", services =>
        {
            services.AddSingleton(_ => TestChat.Db(options));
            services.AddSingleton<IPushDispatcher>(sp =>
                TestPush.Dispatcher(sp.GetRequiredService<MusicHoarderDbContext>(), web));
        });
}
