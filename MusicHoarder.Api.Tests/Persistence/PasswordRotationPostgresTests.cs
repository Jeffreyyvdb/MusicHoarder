using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Persistence;

public class PasswordRotationPostgresTests
{
    /// <summary>A password sign-in writes the account's row, so one that overlaps a rotation waits for it and then
    /// fails: its session never outlives "sign out other devices".</summary>
    [PostgresFact]
    public async Task A_sign_in_with_the_old_password_cannot_commit_around_a_rotation()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        var userId = Guid.NewGuid();
        await using (var seed = pg.NewContext())
        {
            seed.Users.Add(new User
            {
                Id = userId,
                Email = "rotation@test.local",
                EmailNormalized = User.Normalize("rotation@test.local"),
                DisplayName = "Rotation",
                Role = UserRole.Member,
                PasswordHash = "old",
                CreatedAtUtc = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        await using var signIn = pg.NewContext();
        var signingIn = await signIn.Users.SingleAsync(u => u.Id == userId);
        signingIn.LastLoginAtUtc = DateTime.UtcNow;

        await using var rotation = pg.NewContext();
        Task? signInSave = null;
        await rotation.WithUserLockedAsync(userId, async () =>
        {
            signInSave = signIn.SaveChangesAsync();
            Assert.NotSame(signInSave, await Task.WhenAny(signInSave, Task.Delay(TimeSpan.FromMilliseconds(500))));

            (await rotation.Users.SingleAsync(u => u.Id == userId)).PasswordHash = "new";
            return await rotation.SaveChangesAsync();
        }, CancellationToken.None);

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => signInSave!);
    }
}
