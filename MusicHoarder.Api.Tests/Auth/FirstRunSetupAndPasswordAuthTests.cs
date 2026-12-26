using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Auth;

public class FirstRunSetupAndPasswordAuthTests
{
    [Fact]
    public async Task SetupStatus_is_required_for_fresh_owner_and_password_login_is_disabled()
    {
        var (svc, _) = MakeService();

        var status = await svc.GetSetupStatusAsync(default);

        Assert.True(status.SetupRequired);
        Assert.False(status.PasswordLoginEnabled);
    }

    [Fact]
    public async Task A_stranger_cannot_claim_an_instance_whose_owner_email_is_configured()
    {
        var (svc, ctx) = MakeService(ownerEmail: "owner@example.com");

        Assert.False((await svc.GetSetupStatusAsync(default)).SetupRequired);
        var result = await svc.CompleteInitialSetupAsync(
            "stranger@example.com", null, "a long enough password", null, null, default);

        Assert.Equal(InitialSetupStatus.AlreadyCompleted, result.Status);
        await using var db = ctx();
        Assert.Null((await db.Users.SingleAsync(u => u.Id == WellKnownUsers.OwnerId)).PasswordHash);
    }

    [Fact]
    public async Task SetupStatus_is_not_required_when_owner_has_prior_login()
    {
        var (svc, ctx) = MakeService();
        await using (var db = ctx())
        {
            var owner = await db.Users.SingleAsync(u => u.Id == WellKnownUsers.OwnerId);
            owner.LastLoginAtUtc = DateTime.UtcNow.AddDays(-1);
            await db.SaveChangesAsync();
        }

        var status = await svc.GetSetupStatusAsync(default);

        Assert.False(status.SetupRequired);
        Assert.False(status.PasswordLoginEnabled);
    }

    [Fact]
    public async Task SetupStatus_is_not_required_when_owner_has_passkey()
    {
        var (svc, ctx) = MakeService();
        await using (var db = ctx())
        {
            db.WebAuthnCredentials.Add(new WebAuthnCredential
            {
                Id = Guid.NewGuid(),
                UserId = WellKnownUsers.OwnerId,
                CredentialId = [1, 2, 3],
                PublicKey = [4, 5, 6],
                DisplayName = "Touch ID",
                CreatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var status = await svc.GetSetupStatusAsync(default);

        Assert.False(status.SetupRequired);
        Assert.False(status.PasswordLoginEnabled);
    }

    [Fact]
    public async Task CompleteInitialSetup_claims_owner_hashes_password_creates_session_and_locks_subsequent_calls()
    {
        var (svc, ctx) = MakeService();

        var first = await svc.CompleteInitialSetupAsync(
            "admin@myhome.lan",
            "Home Admin",
            "correct-horse-battery-staple",
            "192.168.1.10",
            "Mozilla/5.0",
            default);

        Assert.Equal(InitialSetupStatus.Succeeded, first.Status);
        Assert.NotNull(first.Session);
        Assert.Equal(WellKnownUsers.OwnerId, first.Session!.UserId);

        await using (var db = ctx())
        {
            var owner = await db.Users.SingleAsync(u => u.Id == WellKnownUsers.OwnerId);
            Assert.Equal("admin@myhome.lan", owner.Email);
            Assert.Equal("ADMIN@MYHOME.LAN", owner.EmailNormalized);
            Assert.Equal("Home Admin", owner.DisplayName);
            Assert.NotNull(owner.PasswordHash);
            Assert.NotEqual("correct-horse-battery-staple", owner.PasswordHash);
            Assert.NotNull(owner.LastLoginAtUtc);
        }

        var status = await svc.GetSetupStatusAsync(default);
        Assert.False(status.SetupRequired);
        Assert.True(status.PasswordLoginEnabled);

        var second = await svc.CompleteInitialSetupAsync(
            "attacker@evil.test",
            "Attacker",
            "another-long-password-1234",
            null,
            null,
            default);
        Assert.Equal(InitialSetupStatus.AlreadyCompleted, second.Status);
        Assert.Null(second.Session);
    }

    [Fact]
    public async Task CompleteInitialSetup_enforces_minimum_password_length_and_email_validation()
    {
        var (svc, _) = MakeService();

        var shortPw = await svc.CompleteInitialSetupAsync(
            "admin@myhome.lan", null, "too-short11", null, null, default);
        Assert.Equal(InitialSetupStatus.PasswordTooShort, shortPw.Status);

        var badEmail = await svc.CompleteInitialSetupAsync(
            "not-an-email", null, "valid-long-password-123", null, null, default);
        Assert.Equal(InitialSetupStatus.InvalidEmail, badEmail.Status);

        var demoCollision = await svc.CompleteInitialSetupAsync(
            "demo@musichoarder.local", null, "valid-long-password-123", null, null, default);
        Assert.Equal(InitialSetupStatus.EmailInUse, demoCollision.Status);
    }

    [Fact]
    public async Task CompleteInitialSetup_allows_only_one_winner_under_concurrent_requests()
    {
        var (svc, _) = MakeService();

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 6)
            .Select(i => Task.Run(async () =>
            {
                await start.Task;
                return await svc.CompleteInitialSetupAsync(
                    $"admin{i}@myhome.lan",
                    $"Admin {i}",
                    "valid-long-password-12345",
                    null,
                    null,
                    default);
            }))
            .ToArray();
        start.SetResult();

        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, results.Count(r => r.Status == InitialSetupStatus.Succeeded));
        Assert.Equal(5, results.Count(r => r.Status == InitialSetupStatus.AlreadyCompleted));
    }

    [Fact]
    public async Task LoginWithPassword_succeeds_with_valid_credentials_and_returns_uniform_errors()
    {
        var (svc, _) = MakeService();
        var setup = await svc.CompleteInitialSetupAsync(
            "admin@myhome.lan", "Admin", "correct-horse-battery-staple", null, null, default);
        Assert.Equal(InitialSetupStatus.Succeeded, setup.Status);

        var ok = await svc.LoginWithPasswordAsync(
            "ADMIN@myhome.lan", "correct-horse-battery-staple", "192.168.1.20", "Safari", default);
        Assert.Equal(PasswordLoginStatus.Succeeded, ok.Status);
        Assert.NotNull(ok.Session);

        var wrongPw = await svc.LoginWithPasswordAsync(
            "admin@myhome.lan", "wrong-horse-battery-staple", null, null, default);
        var unknownEmail = await svc.LoginWithPasswordAsync(
            "nobody@myhome.lan", "wrong-horse-battery-staple", null, null, default);
        var shortPw = await svc.LoginWithPasswordAsync(
            "admin@myhome.lan", "short", null, null, default);

        Assert.Equal(PasswordLoginStatus.InvalidCredentials, wrongPw.Status);
        Assert.Equal(PasswordLoginStatus.InvalidCredentials, unknownEmail.Status);
        Assert.Equal(PasswordLoginStatus.InvalidCredentials, shortPw.Status);
    }

    [Fact]
    public async Task LoginWithPassword_rate_limits_per_account_and_clears_after_success()
    {
        var (svc, _) = MakeService(maxFailedAttempts: 3);
        var setup = await svc.CompleteInitialSetupAsync(
            "admin@myhome.lan", "Admin", "correct-horse-battery-staple", null, null, default);
        Assert.Equal(InitialSetupStatus.Succeeded, setup.Status);

        // Two failed attempts still allow a valid login, which resets the failure counter.
        Assert.Equal(PasswordLoginStatus.InvalidCredentials,
            (await svc.LoginWithPasswordAsync("admin@myhome.lan", "wrong-password-1234", null, null, default)).Status);
        Assert.Equal(PasswordLoginStatus.InvalidCredentials,
            (await svc.LoginWithPasswordAsync("admin@myhome.lan", "wrong-password-1234", null, null, default)).Status);
        Assert.Equal(PasswordLoginStatus.Succeeded,
            (await svc.LoginWithPasswordAsync("admin@myhome.lan", "correct-horse-battery-staple", null, null, default)).Status);

        // Three consecutive failures trigger rate limiting.
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(PasswordLoginStatus.InvalidCredentials,
                (await svc.LoginWithPasswordAsync("admin@myhome.lan", "wrong-password-1234", null, null, default)).Status);
        }

        var blocked = await svc.LoginWithPasswordAsync(
            "admin@myhome.lan", "correct-horse-battery-staple", null, null, default);
        Assert.Equal(PasswordLoginStatus.RateLimited, blocked.Status);
        Assert.True(blocked.RetryAfterSeconds is > 0);

        // Unknown emails are also rate-limited identically so the limiter cannot be used for enumeration.
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(PasswordLoginStatus.InvalidCredentials,
                (await svc.LoginWithPasswordAsync("ghost@myhome.lan", "wrong-password-1234", null, null, default)).Status);
        }

        var blockedUnknown = await svc.LoginWithPasswordAsync(
            "ghost@myhome.lan", "wrong-password-1234", null, null, default);
        Assert.Equal(PasswordLoginStatus.RateLimited, blockedUnknown.Status);
    }

    [Fact]
    public async Task Failed_logins_from_strangers_cannot_grow_the_attempt_tracker_without_limit()
    {
        var (svc, _) = MakeService();
        await svc.LoginWithPasswordAsync(new string('a', 500_000) + "@x.lan", "wrong-password-1234", null, null, default);
        Assert.Equal(0, svc.TrackedPasswordAttemptBuckets);

        for (var i = 0; i < 1_100; i++)
            svc.RecordFailedPasswordAttempt($"stranger{i}@x.lan", DateTime.UtcNow, TimeSpan.FromMinutes(15));
        Assert.InRange(svc.TrackedPasswordAttemptBuckets, 1, 1024);
    }

    [Fact]
    public async Task Unknown_email_flood_cannot_evict_real_account_lockout()
    {
        var (svc, _) = MakeService(maxFailedAttempts: 3);
        var setup = await svc.CompleteInitialSetupAsync(
            "admin@myhome.lan", "Admin", "correct-horse-battery-staple", null, null, default);
        Assert.Equal(InitialSetupStatus.Succeeded, setup.Status);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(PasswordLoginStatus.InvalidCredentials,
                (await svc.LoginWithPasswordAsync("admin@myhome.lan", "wrong-password-1234", null, null, default)).Status);
        }

        Assert.Equal(0, svc.TrackedPasswordAttemptBuckets);

        for (var i = 0; i < 1_100; i++)
            svc.RecordFailedPasswordAttempt($"stranger{i}@x.lan", DateTime.UtcNow, TimeSpan.FromMinutes(15));
        Assert.InRange(svc.TrackedPasswordAttemptBuckets, 1, 1024);

        var stillBlocked = await svc.LoginWithPasswordAsync(
            "admin@myhome.lan", "correct-horse-battery-staple", null, null, default);
        Assert.Equal(PasswordLoginStatus.RateLimited, stillBlocked.Status);
        Assert.True(stillBlocked.RetryAfterSeconds is > 0);

        var setPasswordBlocked = await svc.SetPasswordAsync(
            WellKnownUsers.OwnerId, "correct-horse-battery-staple", "new-password-567890", revokeOtherSessions: false, null, default);
        Assert.Equal(UpdatePasswordStatus.RateLimited, setPasswordBlocked.Status);
        Assert.True(setPasswordBlocked.RetryAfterSeconds is > 0);
    }

    [Fact]
    public async Task DemoSeeder_does_not_overwrite_claimed_owner_email_with_default_fallback()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var services = new ServiceCollection();
        services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(dbName));
        var sp = services.BuildServiceProvider();

        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            db.Users.Add(new User
            {
                Id = WellKnownUsers.OwnerId,
                Email = "admin@myhome.lan",
                EmailNormalized = User.Normalize("admin@myhome.lan"),
                DisplayName = "Admin",
                Role = UserRole.Admin,
                PasswordHash = "hashed-value",
                LastLoginAtUtc = DateTime.UtcNow,
                CreatedAtUtc = DateTime.UtcNow,
            });
            db.Users.Add(new User
            {
                Id = WellKnownUsers.DemoId,
                Email = WellKnownUsers.DemoPlaceholderEmail,
                EmailNormalized = User.Normalize(WellKnownUsers.DemoPlaceholderEmail),
                DisplayName = "Demo",
                Role = UserRole.Demo,
                CreatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var authOpts = new AuthOptions
        {
            OwnerEmail = WellKnownUsers.OwnerDefaultEmail,
            DemoUserEmail = "demo@musichoarder.local",
        };
        var seeder = new DemoSeederHostedService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new StaticOptionsMonitor<AuthOptions>(authOpts),
            new StaticOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions()),
            NullLogger<DemoSeederHostedService>.Instance);

        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            await seeder.UpdateUserEmailsAsync(db, authOpts, default);
            var owner = await db.Users.SingleAsync(u => u.Id == WellKnownUsers.OwnerId);
            Assert.Equal("admin@myhome.lan", owner.Email);
        }

        // An explicit non-default OWNER_EMAIL still propagates on restart.
        var customOpts = new AuthOptions
        {
            OwnerEmail = "custom@example.com",
            DemoUserEmail = "demo@musichoarder.local",
        };
        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            await seeder.UpdateUserEmailsAsync(db, customOpts, default);
            var owner = await db.Users.SingleAsync(u => u.Id == WellKnownUsers.OwnerId);
            Assert.Equal("custom@example.com", owner.Email);
        }
    }

    [Fact]
    public async Task SetPassword_sets_rotates_rate_limits_and_optionally_revokes_other_sessions()
    {
        var (svc, ctx) = MakeService(maxFailedAttempts: 2);

        // Passwordless user can set an initial password without supplying a current password.
        var tooShort = await svc.SetPasswordAsync(
            WellKnownUsers.OwnerId, null, "short-pw", revokeOtherSessions: false, null, default);
        Assert.Equal(UpdatePasswordStatus.PasswordTooShort, tooShort.Status);

        var set = await svc.SetPasswordAsync(
            WellKnownUsers.OwnerId, null, "first-local-password-123", revokeOtherSessions: false, null, default);
        Assert.Equal(UpdatePasswordStatus.Succeeded, set.Status);

        // Rotating an existing password requires the current password.
        var missingCurrent = await svc.SetPasswordAsync(
            WellKnownUsers.OwnerId, null, "second-local-password-123", revokeOtherSessions: false, null, default);
        Assert.Equal(UpdatePasswordStatus.CurrentPasswordRequired, missingCurrent.Status);

        // Wrong current password increments the rate limiter.
        var wrong1 = await svc.SetPasswordAsync(
            WellKnownUsers.OwnerId, "wrong-password-123", "second-local-password-123", revokeOtherSessions: false, null, default);
        Assert.Equal(UpdatePasswordStatus.InvalidCurrentPassword, wrong1.Status);

        var wrong2 = await svc.SetPasswordAsync(
            WellKnownUsers.OwnerId, "wrong-password-123", "second-local-password-123", revokeOtherSessions: false, null, default);
        Assert.Equal(UpdatePasswordStatus.InvalidCurrentPassword, wrong2.Status);

        var limited = await svc.SetPasswordAsync(
            WellKnownUsers.OwnerId, "first-local-password-123", "second-local-password-123", revokeOtherSessions: false, null, default);
        Assert.Equal(UpdatePasswordStatus.RateLimited, limited.Status);
        Assert.True(limited.RetryAfterSeconds is > 0);

        // Fresh service for session-revocation check.
        var (svc2, ctx2) = MakeService();
        var setup = await svc2.CompleteInitialSetupAsync(
            "admin@myhome.lan", "Admin", "initial-password-1234", null, null, default);
        Assert.Equal(InitialSetupStatus.Succeeded, setup.Status);
        var currentSession = setup.Session!;
        var otherLogin = await svc2.LoginWithPasswordAsync(
            "admin@myhome.lan", "initial-password-1234", null, null, default);
        Assert.Equal(PasswordLoginStatus.Succeeded, otherLogin.Status);
        var otherSession = otherLogin.Session!;

        var rotated = await svc2.SetPasswordAsync(
            WellKnownUsers.OwnerId,
            "initial-password-1234",
            "rotated-password-5678",
            revokeOtherSessions: true,
            currentSession.Id,
            default);
        Assert.Equal(UpdatePasswordStatus.Succeeded, rotated.Status);
        Assert.Equal(1, rotated.RevokedOtherSessions);

        // Current session stays active; other session is revoked; new password works.
        Assert.NotNull(await svc2.ResolveSessionAsync(currentSession.Id, default));
        Assert.Null(await svc2.ResolveSessionAsync(otherSession.Id, default));
        Assert.Equal(PasswordLoginStatus.Succeeded,
            (await svc2.LoginWithPasswordAsync("admin@myhome.lan", "rotated-password-5678", null, null, default)).Status);
        Assert.Equal(PasswordLoginStatus.InvalidCredentials,
            (await svc2.LoginWithPasswordAsync("admin@myhome.lan", "initial-password-1234", null, null, default)).Status);

        // Demo user cannot set a password even if called directly.
        var demoResult = await svc2.SetPasswordAsync(
            WellKnownUsers.DemoId, null, "demo-password-12345", revokeOtherSessions: false, null, default);
        Assert.Equal(UpdatePasswordStatus.UserUnavailable, demoResult.Status);
        await using var verifyDb = ctx2();
        Assert.Null((await verifyDb.Users.SingleAsync(u => u.Id == WellKnownUsers.DemoId)).PasswordHash);
    }

    [Fact]
    public async Task RemovePassword_enforces_lockout_guard_and_allows_when_passkey_or_email_exists()
    {
        // Console fallback + no passkey => blocked to prevent lockout.
        var (svcNoEmail, ctxNoEmail) = MakeService(isConsoleFallback: true);
        var setup = await svcNoEmail.CompleteInitialSetupAsync(
            "admin@myhome.lan", "Admin", "correct-horse-battery-staple", null, null, default);
        Assert.Equal(InitialSetupStatus.Succeeded, setup.Status);

        var blocked = await svcNoEmail.RemovePasswordAsync(WellKnownUsers.OwnerId, "correct-horse-battery-staple", null, default);
        Assert.Equal(RemovePasswordStatus.NoFallbackMethod, blocked.Status);

        // Enrolling a passkey unlocks password removal.
        await using (var db = ctxNoEmail())
        {
            db.WebAuthnCredentials.Add(new WebAuthnCredential
            {
                Id = Guid.NewGuid(),
                UserId = WellKnownUsers.OwnerId,
                CredentialId = [1, 2, 3],
                PublicKey = [4, 5, 6],
                DisplayName = "MacBook",
                CreatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var removedWithPasskey = await svcNoEmail.RemovePasswordAsync(WellKnownUsers.OwnerId, "correct-horse-battery-staple", null, default);
        Assert.Equal(RemovePasswordStatus.Succeeded, removedWithPasskey.Status);
        await using (var db = ctxNoEmail())
        {
            Assert.Null((await db.Users.SingleAsync(u => u.Id == WellKnownUsers.OwnerId)).PasswordHash);
        }

        // Configured email delivery also allows password removal without a passkey.
        var (svcWithEmail, ctxWithEmail) = MakeService(isConsoleFallback: false);
        await svcWithEmail.CompleteInitialSetupAsync(
            "admin@myhome.lan", "Admin", "correct-horse-battery-staple", null, null, default);
        var removedWithEmail = await svcWithEmail.RemovePasswordAsync(WellKnownUsers.OwnerId, "correct-horse-battery-staple", null, default);
        Assert.Equal(RemovePasswordStatus.Succeeded, removedWithEmail.Status);
        await using (var db = ctxWithEmail())
        {
            Assert.Null((await db.Users.SingleAsync(u => u.Id == WellKnownUsers.OwnerId)).PasswordHash);
        }
    }

    [Fact]
    public async Task RemovePassword_needs_the_current_password_or_a_recent_sign_in()
    {
        var (svc, ctx) = MakeService(isConsoleFallback: false);
        var session = (await svc.CompleteInitialSetupAsync(
            "admin@myhome.lan", "Admin", "correct-horse-battery-staple", null, null, default)).Session!;

        async Task<RemovePasswordStatus> Remove(string? password, Guid? sessionId) =>
            (await svc.RemovePasswordAsync(WellKnownUsers.OwnerId, password, sessionId, default)).Status;

        await using (var db = ctx())
        {
            (await db.Sessions.SingleAsync(s => s.Id == session.Id)).IssuedAtUtc = DateTime.UtcNow.AddHours(-1);
            await db.SaveChangesAsync();
        }
        Assert.Equal(RemovePasswordStatus.CurrentPasswordRequired, await Remove(null, session.Id));
        Assert.Equal(RemovePasswordStatus.InvalidCurrentPassword, await Remove("not-the-password", session.Id));
        await using (var db = ctx())
            Assert.NotNull((await db.Users.SingleAsync(u => u.Id == WellKnownUsers.OwnerId)).PasswordHash);

        await using (var db = ctx())
        {
            (await db.Sessions.SingleAsync(s => s.Id == session.Id)).IssuedAtUtc = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }
        await using (var db = ctx())
        {
            (await db.Sessions.SingleAsync(s => s.Id == session.Id)).RevokedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        Assert.Equal(RemovePasswordStatus.CurrentPasswordRequired, await Remove(null, session.Id));

        await using (var db = ctx())
        {
            (await db.Sessions.SingleAsync(s => s.Id == session.Id)).RevokedAtUtc = null;
            await db.SaveChangesAsync();
        }
        Assert.Equal(RemovePasswordStatus.Succeeded, await Remove(null, session.Id));
    }

    private static (AuthService Service, Func<MusicHoarderDbContext> NewContext) MakeService(
        int maxFailedAttempts = 5,
        string ownerEmail = WellKnownUsers.OwnerDefaultEmail,
        bool isConsoleFallback = true)
    {
        var dbName = Guid.NewGuid().ToString("N");
        var services = new ServiceCollection();
        services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(dbName));
        var sp = services.BuildServiceProvider();

        using (var db = sp.GetRequiredService<MusicHoarderDbContext>())
        {
            db.Users.Add(new User
            {
                Id = WellKnownUsers.OwnerId,
                Email = WellKnownUsers.OwnerDefaultEmail,
                EmailNormalized = User.Normalize(WellKnownUsers.OwnerDefaultEmail),
                DisplayName = "Owner",
                Role = UserRole.Admin,
                CreatedAtUtc = DateTime.UtcNow,
            });
            db.Users.Add(new User
            {
                Id = WellKnownUsers.DemoId,
                Email = "demo@musichoarder.local",
                EmailNormalized = User.Normalize("demo@musichoarder.local"),
                DisplayName = "Demo",
                Role = UserRole.Demo,
                CreatedAtUtc = DateTime.UtcNow,
            });
            db.SaveChanges();
        }

        var options = new AuthOptions
        {
            OwnerEmail = ownerEmail,
            DemoUserEmail = "demo@musichoarder.local",
            PasswordLoginMaxFailedAttempts = maxFailedAttempts,
            PasswordLoginLockoutWindowMinutes = 15,
        };

        var svc = new AuthService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new NullMagicLinkSender(isConsoleFallback),
            new FakeHostEnv(),
            new StaticOptionsMonitor<AuthOptions>(options),
            NullLogger<AuthService>.Instance);

        return (svc, () => sp.CreateScope().ServiceProvider.GetRequiredService<MusicHoarderDbContext>());
    }

    private sealed class NullMagicLinkSender(bool isConsoleFallback = true) : IMagicLinkSender
    {
        public bool IsConsoleFallback => isConsoleFallback;
        public Task<LinkDelivery> SendAsync(User user, string callbackUrl, CancellationToken ct) =>
            Task.FromResult(isConsoleFallback ? LinkDelivery.Console : LinkDelivery.Email);
        public Task<LinkDelivery> SendAccountDeletedAsync(Guid userId, string email, CancellationToken ct = default) =>
            Task.FromResult(LinkDelivery.Console);

        public Task<LinkDelivery> SendInviteAsync(User inviter, string recipientEmail, string inviteUrl, CancellationToken ct) =>
            Task.FromResult(isConsoleFallback ? LinkDelivery.Console : LinkDelivery.Email);
    }

    private sealed class FakeHostEnv : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = "/tmp";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
