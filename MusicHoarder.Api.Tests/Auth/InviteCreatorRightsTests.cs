using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.Middleware;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Auth;

/// <summary>An invite is worth no more than the admin rights of the account that minted it.</summary>
public class InviteCreatorRightsTests
{
    private static readonly Guid FormerAdminId = Guid.NewGuid();
    private static readonly Guid OtherMemberId = Guid.NewGuid();

    [Theory]
    [InlineData("other-member@example.test")] // an existing member's account
    [InlineData("alternate@example.test")]    // a new account
    public async Task Invite_minted_by_a_removed_admin_signs_nobody_in(string email)
    {
        var (svc, ctx) = Make();
        var minted = await svc.CreateOrRotateInviteAsync(FormerAdminId, email, default);
        Assert.NotNull(minted);

        // The owner's two real actions: demote, then remove.
        await Demote(svc, ctx);
        await using (var db = ctx())
        {
            var removed = await FriendsEndpoints.RemoveFriend(
                FormerAdminId, db, new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser), svc, default);
            Assert.Equal(204, Assert.IsAssignableFrom<IStatusCodeHttpResult>(removed).StatusCode);
        }

        var session = await AcceptAnonymously(svc, minted!.RawToken);

        await using var after = ctx();
        Assert.Null(session);
        Assert.Empty(await after.Sessions.ToListAsync());
        Assert.Equal(3, await after.Users.CountAsync());
    }

    [Fact]
    public async Task Invite_minted_by_a_demoted_admin_signs_nobody_in()
    {
        var (svc, ctx) = Make();
        var minted = await svc.CreateOrRotateInviteAsync(FormerAdminId, "alternate@example.test", default);
        await Demote(svc, ctx);

        Assert.Null(await AcceptAnonymously(svc, minted!.RawToken));
        Assert.Null(await svc.PeekInviteAsync(minted.RawToken, default));
    }

    [Fact]
    public async Task Invite_minted_by_a_current_admin_still_works()
    {
        var (svc, _) = Make();
        var minted = await svc.CreateOrRotateInviteAsync(FormerAdminId, "alternate@example.test", default);
        Assert.NotNull(await svc.PeekInviteAsync(minted!.RawToken, default));
        Assert.NotNull(await AcceptAnonymously(svc, minted.RawToken));
    }

    [Fact]
    public async Task Re_promoting_an_admin_does_not_restore_old_invites()
    {
        var (svc, ctx) = Make();
        var minted = await svc.CreateOrRotateInviteAsync(FormerAdminId, "alternate@example.test", default);
        await Demote(svc, ctx);
        await using (var db = ctx())
        {
            var result = await FriendsEndpoints.UpdateCapabilities(
                FormerAdminId, new FriendsEndpoints.UpdateCapabilitiesRequest(["Administer"]), db,
                new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser), svc,
                Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions()), default);
            Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        }

        Assert.Null(await AcceptAnonymously(svc, minted!.RawToken));
        Assert.Null(await svc.PeekInviteAsync(minted.RawToken, default));
    }

    private static async Task<Session?> AcceptAnonymously(AuthService svc, string token)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/invite/accept";
        context.Request.Method = HttpMethods.Post;
        Session? session = null;
        var called = false;
        var middleware = new RequireAuthMiddleware(async _ =>
        {
            called = true;
            session = await svc.AcceptInviteAsync(token, null, null, default);
        });
        await middleware.InvokeAsync(context, new TestCurrentUserAccessor());
        Assert.True(called);
        return session;
    }

    private static async Task Demote(AuthService svc, Func<MusicHoarderDbContext> ctx)
    {
        await using (var db = ctx())
        {
            var result = await FriendsEndpoints.UpdateCapabilities(
                FormerAdminId, new FriendsEndpoints.UpdateCapabilitiesRequest([]), db,
                new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser), svc,
                Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions()), default);
            Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        }
        await using var check = ctx();
        Assert.Equal(UserRole.Member, (await check.Users.SingleAsync(u => u.Id == FormerAdminId)).Role);
    }

    private static (AuthService Service, Func<MusicHoarderDbContext> Ctx) Make()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            // UpdateCapabilities opens a transaction, which the in-memory store ignores.
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options;
        using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Users.AddRange(
                NewUser(TestUsers.OwnerId, "owner@example.test", UserRole.Admin),
                NewUser(FormerAdminId, "former-admin@example.test", UserRole.Admin),
                NewUser(OtherMemberId, "other-member@example.test", UserRole.Member));
            seed.SaveChanges();
        }
        var services = new ServiceCollection();
        services.AddScoped(_ => new MusicHoarderDbContext(options));
        var svc = new AuthService(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new ConsoleMagicLinkSender(NullLogger<ConsoleMagicLinkSender>.Instance),
            new TestHostEnvironment("Production"),
            new TestOptionsMonitor<AuthOptions>(new AuthOptions()),
            NullLogger<AuthService>.Instance);
        return (svc, () => new MusicHoarderDbContext(options));
    }

    private static User NewUser(Guid id, string email, UserRole role) => new()
    {
        Id = id, Email = email, EmailNormalized = User.Normalize(email), Role = role, CreatedAtUtc = DateTime.UtcNow,
    };

    private sealed class TestHostEnvironment(string env) : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = env;
        public string ApplicationName { get; set; } = "MusicHoarder.Api.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private sealed class TestOptionsMonitor<T>(T value) : Microsoft.Extensions.Options.IOptionsMonitor<T> where T : class
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
