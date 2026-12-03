using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Persistence;

public sealed class DownloadOwnersTests
{
    private static readonly Guid Revoked = Guid.NewGuid();
    private static readonly Guid Disabled = Guid.NewGuid();
    private static readonly Guid PromotedAdmin = Guid.NewGuid();
    private static readonly Guid ListenerOnly = Guid.NewGuid();

    [PostgresFact]
    public async Task Hosted_storage_adds_the_enabled_accounts_that_may_download_after_the_library_owner()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        SeedAccounts(db);
        await db.SaveChangesAsync();

        var eligible = await DownloadOwners.EligibleAsync(db, StorageMode.Hosted, default);

        Assert.Equal(WellKnownUsers.OwnerId, eligible[0]);
        Assert.Equal(
            new[] { TestUsers.FriendId, PromotedAdmin }.Order(),
            eligible.Skip(1).Order());
    }

    [PostgresFact]
    public async Task Folder_storage_downloads_for_the_library_owner_alone()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        SeedAccounts(db);
        await db.SaveChangesAsync();

        Assert.Equal([WellKnownUsers.OwnerId], await DownloadOwners.EligibleAsync(db, StorageMode.Folders, default));
    }

    private static void SeedAccounts(MusicHoarderDbContext db)
    {
        db.Users.AddRange(
            Account(TestUsers.FriendId, UserRole.Member, Capability.DownloadMusic | Capability.TrackListening),
            Account(Revoked, UserRole.Member, Capability.TrackListening | Capability.ManageOwnShares),
            Account(Disabled, UserRole.Member, Capability.DownloadMusic, disabled: true),
            Account(PromotedAdmin, UserRole.Admin, Capability.None),
            Account(ListenerOnly, UserRole.Member, Capability.None));
    }

    internal static User Account(Guid id, UserRole role, Capability capabilities, bool disabled = false) => new()
    {
        Id = id,
        Email = $"{id:N}@test.local",
        EmailNormalized = User.Normalize($"{id:N}@test.local"),
        Role = role,
        Capabilities = capabilities,
        IsDisabled = disabled,
        CreatedAtUtc = DateTime.UtcNow,
    };
}
