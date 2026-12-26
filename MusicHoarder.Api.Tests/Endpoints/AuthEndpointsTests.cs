using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>
/// Rename-self via PATCH /api/auth/me: persists the trimmed name, folds empty to null (UI falls
/// back to the email), rejects over-long names, and 401s without a session. Demo/friend denial is
/// covered by the read-only middleware tests, not here — the handler itself only needs a session.
/// </summary>
public class AuthEndpointsTests
{
    [Fact]
    public async Task UpdateMe_renames_and_returns_updated_user()
    {
        var options = Setup();
        await using var db = new MusicHoarderDbContext(options);

        var result = await AuthEndpoints.UpdateMe(
            new UpdateMeBody("  Jeffrey  "), OwnerAccessor(), db, Storage(StorageMode.Folders), new StubPasswordAuthService(), CancellationToken.None);

        var value = Value(result);
        Assert.Equal("Jeffrey", GetProperty<string?>(value, "displayName"));
        Assert.Equal("owner@example.com", GetProperty<string>(value, "email"));
        Assert.Equal("Admin", GetProperty<string>(value, "role"));

        await using var verify = new MusicHoarderDbContext(options);
        Assert.Equal("Jeffrey", (await verify.Users.SingleAsync(u => u.Id == TestUsers.OwnerId)).DisplayName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task UpdateMe_empty_name_clears_to_null(string? input)
    {
        var options = Setup();
        await using var db = new MusicHoarderDbContext(options);

        var result = await AuthEndpoints.UpdateMe(
            new UpdateMeBody(input), OwnerAccessor(), db, Storage(StorageMode.Folders), new StubPasswordAuthService(), CancellationToken.None);

        Assert.Null(GetProperty<string?>(Value(result), "displayName"));

        await using var verify = new MusicHoarderDbContext(options);
        Assert.Null((await verify.Users.SingleAsync(u => u.Id == TestUsers.OwnerId)).DisplayName);
    }

    [Fact]
    public async Task UpdateMe_over_100_chars_is_400_and_does_not_persist()
    {
        var options = Setup();
        await using var db = new MusicHoarderDbContext(options);

        var result = await AuthEndpoints.UpdateMe(
            new UpdateMeBody(new string('x', 101)), OwnerAccessor(), db, Storage(StorageMode.Folders), new StubPasswordAuthService(), CancellationToken.None);

        Assert.Equal(StatusCodes.Status400BadRequest, ((IStatusCodeHttpResult)result).StatusCode);

        await using var verify = new MusicHoarderDbContext(options);
        Assert.Equal("Owner", (await verify.Users.SingleAsync(u => u.Id == TestUsers.OwnerId)).DisplayName);
    }

    [Fact]
    public async Task UpdateMe_unauthenticated_is_401()
    {
        var options = Setup();
        await using var db = new MusicHoarderDbContext(options);

        var result = await AuthEndpoints.UpdateMe(
            new UpdateMeBody("Anyone"), new TestCurrentUserAccessor(null), db, Storage(StorageMode.Folders), new StubPasswordAuthService(), CancellationToken.None);

        Assert.Equal(StatusCodes.Status401Unauthorized, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Fact]
    public async Task UpdateMe_disabled_user_is_403()
    {
        var options = Setup();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var owner = await seed.Users.SingleAsync(u => u.Id == TestUsers.OwnerId);
            owner.IsDisabled = true;
            await seed.SaveChangesAsync();
        }

        await using var db = new MusicHoarderDbContext(options);
        var result = await AuthEndpoints.UpdateMe(
            new UpdateMeBody("Jeffrey"), OwnerAccessor(), db, Storage(StorageMode.Folders), new StubPasswordAuthService(), CancellationToken.None);

        Assert.Equal(StatusCodes.Status403Forbidden, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Fact]
    public void GetMe_returns_hasPassword_and_emailDeliveryConfigured()
    {
        var adminWithPassword = new CurrentUser(
            TestUsers.OwnerId, "owner@example.com", UserRole.Admin, "Owner", CapabilityDefaults.All, HasPassword: true);
        var memberWithoutPassword = new CurrentUser(
            TestUsers.FriendId, "member@example.com", UserRole.Member, "Member", Capability.None, HasPassword: false);

        var adminResult = AuthEndpoints.GetMe(
            new TestCurrentUserAccessor(adminWithPassword),
            new StubMagicLinkSender(isConsoleFallback: true),
            Storage(StorageMode.Folders));
        var adminValue = Value(adminResult);
        Assert.True(GetProperty<bool>(adminValue, "hasPassword"));
        Assert.False(GetProperty<bool>(adminValue, "emailDeliveryConfigured"));

        var memberResult = AuthEndpoints.GetMe(
            new TestCurrentUserAccessor(memberWithoutPassword),
            new StubMagicLinkSender(isConsoleFallback: false),
            Storage(StorageMode.Folders));
        var memberValue = Value(memberResult);
        Assert.False(GetProperty<bool>(memberValue, "hasPassword"));
        Assert.True(GetProperty<bool>(memberValue, "emailDeliveryConfigured"));
    }

    [Theory]
    [InlineData(StorageMode.Hosted, UserRole.Member, true)]
    [InlineData(StorageMode.Folders, UserRole.Member, false)]
    [InlineData(StorageMode.Folders, UserRole.Admin, true)]
    public async Task An_account_is_offered_requests_only_where_they_are_accepted(StorageMode storage, UserRole role, bool offered)
    {
        var id = role == UserRole.Admin ? TestUsers.OwnerId : TestUsers.FriendId;
        await using var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Users.Add(new User { Id = id, Email = "a@example.com", Role = role, Capabilities = Capability.DownloadMusic });
        await db.SaveChangesAsync();
        var accessor = new TestCurrentUserAccessor(new CurrentUser(id, "a@example.com", role, "A", Capability.DownloadMusic));

        var me = Value(AuthEndpoints.GetMe(accessor, new StubMagicLinkSender(isConsoleFallback: true), Storage(storage)));
        var renamed = Value(await AuthEndpoints.UpdateMe(new UpdateMeBody("B"), accessor, db, Storage(storage), new StubPasswordAuthService(), default));

        foreach (var answer in new[] { me, renamed })
            Assert.Equal(offered, GetProperty<IEnumerable<string>>(answer, "capabilities").Contains("DownloadMusic"));
    }

    private static IOptions<MusicEnricherOptions> Storage(StorageMode mode) =>
        Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { StorageMode = mode });

    [Fact]
    public async Task UpdatePassword_and_RemovePassword_reject_anonymous_and_demo()
    {
        var ctx = new DefaultHttpContext();
        var auth = new StubPasswordAuthService();

        var anonUpdate = await AuthEndpoints.UpdatePassword(
            new UpdatePasswordBody(null, "long-enough-password"), ctx, new TestCurrentUserAccessor(null), auth, CancellationToken.None);
        Assert.Equal(StatusCodes.Status401Unauthorized, ((IStatusCodeHttpResult)anonUpdate).StatusCode);

        var demoUpdate = await AuthEndpoints.UpdatePassword(
            new UpdatePasswordBody(null, "long-enough-password"), ctx, new TestCurrentUserAccessor(TestCurrentUserAccessor.DemoUser), auth, CancellationToken.None);
        Assert.Equal(StatusCodes.Status403Forbidden, ((IStatusCodeHttpResult)demoUpdate).StatusCode);

        var anonRemove = await AuthEndpoints.RemovePassword(
            null, ctx, new TestCurrentUserAccessor(null), auth, CancellationToken.None);
        Assert.Equal(StatusCodes.Status401Unauthorized, ((IStatusCodeHttpResult)anonRemove).StatusCode);

        var demoRemove = await AuthEndpoints.RemovePassword(
            null, ctx, new TestCurrentUserAccessor(TestCurrentUserAccessor.DemoUser), auth, CancellationToken.None);
        Assert.Equal(StatusCodes.Status403Forbidden, ((IStatusCodeHttpResult)demoRemove).StatusCode);
    }

    [Fact]
    public async Task RemovePassword_returns_409_when_no_fallback_signin_method()
    {
        var auth = new StubPasswordAuthService
        {
            RemoveResult = new RemovePasswordResult(RemovePasswordStatus.NoFallbackMethod),
        };

        var result = await AuthEndpoints.RemovePassword(null, new DefaultHttpContext(), OwnerAccessor(), auth, CancellationToken.None);
        Assert.Equal(StatusCodes.Status409Conflict, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Theory]
    [InlineData(RemovePasswordStatus.CurrentPasswordRequired, StatusCodes.Status400BadRequest)]
    [InlineData(RemovePasswordStatus.InvalidCurrentPassword, StatusCodes.Status401Unauthorized)]
    [InlineData(RemovePasswordStatus.RateLimited, StatusCodes.Status429TooManyRequests)]
    public async Task RemovePassword_reports_a_failed_password_check(RemovePasswordStatus status, int expected)
    {
        var auth = new StubPasswordAuthService { RemoveResult = new RemovePasswordResult(status) };

        var result = await AuthEndpoints.RemovePassword(
            new RemovePasswordBody("wrong"), new DefaultHttpContext(), OwnerAccessor(), auth, CancellationToken.None);

        Assert.Equal(expected, ((IStatusCodeHttpResult)result).StatusCode);
    }

    // -- helpers --

    private sealed class StubMagicLinkSender(bool isConsoleFallback) : IMagicLinkSender
    {
        public bool IsConsoleFallback => isConsoleFallback;
        public Task<LinkDelivery> SendAsync(User user, string magicLinkUrl, CancellationToken ct = default) =>
            Task.FromResult(isConsoleFallback ? LinkDelivery.Console : LinkDelivery.Email);
        public Task<LinkDelivery> SendAccountDeletedAsync(Guid userId, string email, CancellationToken ct = default) =>
            Task.FromResult(LinkDelivery.Console);

        public Task<LinkDelivery> SendInviteAsync(User inviter, string inviteeEmail, string inviteUrl, CancellationToken ct = default) =>
            Task.FromResult(isConsoleFallback ? LinkDelivery.Console : LinkDelivery.Email);
    }

    private sealed class StubPasswordAuthService : IAuthService
    {
        public UpdatePasswordResult SetResult { get; set; } = new(UpdatePasswordStatus.Succeeded);
        public RemovePasswordResult RemoveResult { get; set; } = new(RemovePasswordStatus.Succeeded);

        public Task<UpdatePasswordResult> SetPasswordAsync(Guid userId, string? currentPassword, string newPassword, bool revokeOtherSessions, Guid? currentSessionId, CancellationToken ct)
            => Task.FromResult(SetResult);
        public Task<RemovePasswordResult> RemovePasswordAsync(Guid userId, string? currentPassword, Guid? currentSessionId, CancellationToken ct)
            => Task.FromResult(RemoveResult);

        public Task<RequestLinkResult?> RequestLinkAsync(string email, string frontendBaseUrl, string? client, string? ip, string? userAgent, CancellationToken ct) => throw new NotSupportedException();
        public Task<Session?> ConsumeLinkAsync(string rawToken, string? ip, string? userAgent, CancellationToken ct) => throw new NotSupportedException();
        public Task<Session?> StartDemoSessionAsync(string? ip, string? userAgent, CancellationToken ct) => throw new NotSupportedException();
        public Task<(Session Session, User User)?> ResolveSessionAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public void InvalidateSession(Guid sessionId) { }
        public void InvalidateUser(Guid userId) { }
        public Task<IReadOnlyList<(Session Session, User User)>> ResolveSessionsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct) => throw new NotSupportedException();
        public Task RevokeAsync(Guid sessionId, bool allForUser, CancellationToken ct) => throw new NotSupportedException();
        public Task<InviteMintResult?> CreateOrRotateInviteAsync(Guid ownerUserId, string email, CancellationToken ct) => throw new NotSupportedException();
        public Task<InvitePeekResult?> PeekInviteAsync(string rawToken, CancellationToken ct) => throw new NotSupportedException();
        public Task<Session?> AcceptInviteAsync(string rawToken, string? ip, string? userAgent, CancellationToken ct) => throw new NotSupportedException();
        public Task<SetupStatusResult> GetSetupStatusAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<InitialSetupResult> CompleteInitialSetupAsync(string email, string? displayName, string password, string? ip, string? userAgent, CancellationToken ct) => throw new NotSupportedException();
        public Task<PasswordLoginResult> LoginWithPasswordAsync(string email, string password, string? ip, string? userAgent, CancellationToken ct) => throw new NotSupportedException();
        public Task<PairingTokenCreateResult> CreatePairingTokenAsync(Guid userId, string origin, string? ip, string? userAgent, CancellationToken ct) => throw new NotSupportedException();
        public Task<PairingExchangeResult> ExchangePairingTokenAsync(string rawToken, string? expectedOrigin, string? ip, string? userAgent, CancellationToken ct) => throw new NotSupportedException();
        public Task<QuickConnectInitiateResult> InitiateQuickConnectAsync(string? ip, string? userAgent, CancellationToken ct) => throw new NotSupportedException();
        public Task<QuickConnectDecisionResult> RespondQuickConnectAsync(Guid userId, string code, bool approve, CancellationToken ct) => throw new NotSupportedException();
        public Task<QuickConnectPollResult> PollQuickConnectAsync(string secret, string? ip, string? userAgent, CancellationToken ct) => throw new NotSupportedException();
    }

    private static DbContextOptions<MusicHoarderDbContext> Setup()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        using var seed = new MusicHoarderDbContext(options);
        seed.Users.Add(new User
        {
            Id = TestUsers.OwnerId,
            Email = "owner@example.com",
            EmailNormalized = User.Normalize("owner@example.com"),
            DisplayName = "Owner",
            Role = UserRole.Admin,
            CreatedAtUtc = DateTime.UtcNow,
        });
        seed.SaveChanges();

        return options;
    }

    private static TestCurrentUserAccessor OwnerAccessor() =>
        new(TestCurrentUserAccessor.OwnerUser);

    private static object Value(IResult result)
        => result.GetType().GetProperty("Value")!.GetValue(result)!;

    private static T GetProperty<T>(object obj, string name)
    {
        var prop = obj.GetType().GetProperty(name);
        Assert.NotNull(prop);
        return (T)prop!.GetValue(obj)!;
    }
}
