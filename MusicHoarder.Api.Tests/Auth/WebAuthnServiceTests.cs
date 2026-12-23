using Fido2NetLib;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Auth;

public class WebAuthnServiceTests
{
    [Fact]
    public async Task BeginRegistration_returns_options_for_owner()
    {
        var (svc, _) = MakeService();
        var options = await svc.BeginRegistrationAsync(WellKnownUsers.OwnerId, default);

        Assert.NotNull(options);
        Assert.NotNull(options!.Challenge);
        Assert.NotEmpty(options.Challenge);
        Assert.Equal(WellKnownUsers.OwnerId.ToByteArray(), options.User.Id);
    }

    [Fact]
    public async Task BeginRegistration_returns_null_for_unknown_user()
    {
        var (svc, _) = MakeService();
        var options = await svc.BeginRegistrationAsync(Guid.NewGuid(), default);

        Assert.Null(options);
    }

    [Fact]
    public void BeginAuthentication_issues_challenge_with_empty_allow_list()
    {
        var (svc, _) = MakeService();
        var options = svc.BeginAuthentication();

        Assert.NotNull(options.Challenge);
        Assert.NotEmpty(options.Challenge);
        Assert.True(options.AllowCredentials is null || options.AllowCredentials.Count == 0);
    }

    [Fact]
    public async Task List_returns_only_the_users_credentials_newest_first()
    {
        var (svc, ctx) = MakeService();
        await using (var db = ctx())
        {
            db.WebAuthnCredentials.AddRange(
                NewCredential(WellKnownUsers.OwnerId, "old", DateTime.UtcNow.AddDays(-2)),
                NewCredential(WellKnownUsers.OwnerId, "new", DateTime.UtcNow),
                NewCredential(WellKnownUsers.DemoId, "demo", DateTime.UtcNow));
            await db.SaveChangesAsync();
        }

        var owned = await svc.ListCredentialsAsync(WellKnownUsers.OwnerId, default);

        Assert.Equal(2, owned.Count);
        Assert.Equal("new", owned[0].DisplayName);
        Assert.Equal("old", owned[1].DisplayName);
    }

    [Fact]
    public async Task Delete_removes_only_own_credential()
    {
        var (svc, ctx) = MakeService();
        var ownerCred = NewCredential(WellKnownUsers.OwnerId, "owner", DateTime.UtcNow);
        var demoCred = NewCredential(WellKnownUsers.DemoId, "demo", DateTime.UtcNow);
        await using (var db = ctx())
        {
            db.WebAuthnCredentials.AddRange(ownerCred, demoCred);
            await db.SaveChangesAsync();
        }

        // Owner cannot delete the demo user's credential.
        Assert.Equal(DeletePasskeyResult.NotFound, await svc.DeleteCredentialAsync(WellKnownUsers.OwnerId, demoCred.Id, default));
        // Owner can delete their own.
        Assert.Equal(DeletePasskeyResult.Removed, await svc.DeleteCredentialAsync(WellKnownUsers.OwnerId, ownerCred.Id, default));

        await using var verify = ctx();
        Assert.Null(await verify.WebAuthnCredentials.FindAsync(ownerCred.Id));
        Assert.NotNull(await verify.WebAuthnCredentials.FindAsync(demoCred.Id));
    }

    [Fact]
    public async Task Delete_keeps_the_last_passkey_when_nothing_else_signs_the_user_in()
    {
        var (svc, ctx) = MakeService(isConsoleFallback: true);
        var first = NewCredential(WellKnownUsers.OwnerId, "first", DateTime.UtcNow);
        var last = NewCredential(WellKnownUsers.OwnerId, "last", DateTime.UtcNow);
        await using (var db = ctx())
        {
            db.WebAuthnCredentials.AddRange(first, last);
            await db.SaveChangesAsync();
        }

        Assert.Equal(DeletePasskeyResult.Removed, await svc.DeleteCredentialAsync(WellKnownUsers.OwnerId, first.Id, default));
        Assert.Equal(DeletePasskeyResult.LastSignInMethod, await svc.DeleteCredentialAsync(WellKnownUsers.OwnerId, last.Id, default));

        await using (var db = ctx())
        {
            (await db.Users.SingleAsync(u => u.Id == WellKnownUsers.OwnerId)).PasswordHash = "hash";
            await db.SaveChangesAsync();
        }
        Assert.Equal(DeletePasskeyResult.Removed, await svc.DeleteCredentialAsync(WellKnownUsers.OwnerId, last.Id, default));
    }

    [Fact]
    public async Task CompleteAuthentication_reports_an_unknown_credential()
    {
        var (svc, _) = MakeService();
        var assertion = UnknownAssertion(MemberId);

        var result = await svc.CompleteAuthenticationAsync(
            assertion, svc.BeginAuthentication(), null, null, default);

        Assert.Null(result.Session);
        Assert.Equal(PasskeySignInFailure.UnknownCredential, result.Failure);
    }

    [Theory]
    [MemberData(nameof(SharedUserIds))]
    public async Task CompleteAuthentication_never_reports_unknown_for_a_shared_user_handle(Guid sharedId)
    {
        // Every instance has the frozen owner id, so a passkey unknown here may be live on another
        // instance with the same RP id: telling the password manager to drop it would break that one.
        var (svc, _) = MakeService();
        var assertion = UnknownAssertion(sharedId);

        var result = await svc.CompleteAuthenticationAsync(
            assertion, svc.BeginAuthentication(), null, null, default);

        Assert.Null(result.Session);
        Assert.Equal(PasskeySignInFailure.Rejected, result.Failure);
    }

    public static TheoryData<Guid> SharedUserIds => new() { WellKnownUsers.OwnerId, WellKnownUsers.DemoId };

    [Fact]
    public async Task SignalInfo_carries_the_registration_identity_and_own_credential_ids()
    {
        var (svc, ctx) = MakeService();
        var own = NewCredential(MemberId, "member", DateTime.UtcNow);
        var other = NewCredential(WellKnownUsers.OwnerId, "owner", DateTime.UtcNow);
        await using (var db = ctx())
        {
            db.WebAuthnCredentials.AddRange(own, other);
            await db.SaveChangesAsync();
        }

        var info = await svc.GetSignalInfoAsync(MemberId, default);

        Assert.NotNull(info);
        Assert.Equal("localhost", info.RpId);
        // The user handle a passkey was registered with: the user id's bytes, base64url.
        Assert.Equal(MemberId.ToByteArray(), System.Buffers.Text.Base64Url.DecodeFromChars(info.UserId));
        Assert.Equal("member@example.com", info.Name);
        Assert.Equal("Member", info.DisplayName);
        Assert.NotNull(info.CredentialIds);
        var id = Assert.Single(info.CredentialIds);
        Assert.Equal(own.CredentialId, System.Buffers.Text.Base64Url.DecodeFromChars(id));
    }

    [Fact]
    public async Task SignalInfo_lists_no_credentials_for_a_shared_user_handle()
    {
        var (svc, ctx) = MakeService();
        await using (var db = ctx())
        {
            db.WebAuthnCredentials.Add(NewCredential(WellKnownUsers.OwnerId, "owner", DateTime.UtcNow));
            await db.SaveChangesAsync();
        }

        var info = await svc.GetSignalInfoAsync(WellKnownUsers.OwnerId, default);

        // Name and display name are still safe to signal; the full list is not.
        Assert.NotNull(info);
        Assert.Equal("Owner", info.DisplayName);
        Assert.Null(info.CredentialIds);
    }

    [Fact]
    public async Task SignalInfo_is_null_for_an_unknown_user()
    {
        var (svc, _) = MakeService();
        Assert.Null(await svc.GetSignalInfoAsync(Guid.NewGuid(), default));
    }

    // -- helpers --

    private static readonly Guid MemberId = new("5b1c2d3e-4f50-4617-8a9b-0c1d2e3f4a5b");

    /// <summary>An assertion for a credential id no row has, carrying <paramref name="userId"/>'s handle.</summary>
    private static AuthenticatorAssertionRawResponse UnknownAssertion(Guid userId) => new()
    {
        RawId = [9, 9, 9],
        Id = "unknown",
        Response = new AuthenticatorAssertionRawResponse.AssertionResponse
        {
            AuthenticatorData = [],
            Signature = [],
            ClientDataJson = [],
            UserHandle = userId.ToByteArray(),
        },
    };

    private static WebAuthnCredential NewCredential(Guid userId, string name, DateTime createdAtUtc) =>
        new()
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            CredentialId = Guid.NewGuid().ToByteArray(),
            PublicKey = [1, 2, 3],
            SignCount = 0,
            AaGuid = Guid.Empty,
            DisplayName = name,
            CreatedAtUtc = createdAtUtc,
        };

    private static (IWebAuthnService Service, Func<MusicHoarderDbContext> CreateCtx) MakeService(bool isConsoleFallback = false)
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Users.AddRange(
                new User
                {
                    Id = WellKnownUsers.OwnerId,
                    Email = "owner@example.com",
                    EmailNormalized = User.Normalize("owner@example.com"),
                    DisplayName = "Owner",
                    Role = UserRole.Admin,
                    CreatedAtUtc = DateTime.UtcNow,
                },
                new User
                {
                    Id = MemberId,
                    Email = "member@example.com",
                    EmailNormalized = User.Normalize("member@example.com"),
                    DisplayName = "Member",
                    Role = UserRole.Member,
                    CreatedAtUtc = DateTime.UtcNow,
                },
                new User
                {
                    Id = WellKnownUsers.DemoId,
                    Email = "demo@example.com",
                    EmailNormalized = User.Normalize("demo@example.com"),
                    DisplayName = "Demo",
                    Role = UserRole.Demo,
                    CreatedAtUtc = DateTime.UtcNow,
                });
            seed.SaveChanges();
        }

        var services = new ServiceCollection();
        services.AddSingleton(options);
        services.AddScoped(sp => new MusicHoarderDbContext(sp.GetRequiredService<DbContextOptions<MusicHoarderDbContext>>()));
        var sp = services.BuildServiceProvider();

        var fido2 = new Fido2(new Fido2Configuration
        {
            RPID = "localhost",
            RPName = "MusicHoarder Tests",
            Origins = new HashSet<string> { "https://localhost" },
        });

        var svc = new WebAuthnService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            fido2,
            new TestOptionsMonitor<AuthOptions>(new AuthOptions { SessionLifetimeDays = 30 }),
            new StubMagicLinkSender(isConsoleFallback),
            NullLogger<WebAuthnService>.Instance);

        MusicHoarderDbContext CreateCtx() => new(options);
        return (svc, CreateCtx);
    }

    private sealed class StubMagicLinkSender(bool isConsoleFallback) : IMagicLinkSender
    {
        public bool IsConsoleFallback => isConsoleFallback;
        public Task<LinkDelivery> SendAsync(User user, string magicLinkUrl, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<LinkDelivery> SendInviteAsync(User inviter, string inviteeEmail, string inviteUrl, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class TestOptionsMonitor<T>(T value) : IOptionsMonitor<T> where T : class
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
