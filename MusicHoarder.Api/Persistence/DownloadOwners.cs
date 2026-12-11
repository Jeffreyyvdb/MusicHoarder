using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Persistence;

/// <summary>
/// The one place that answers "whose requests may the pipeline fetch right now", beside
/// <see cref="LibraryOwner"/>. Every per-owner loop (the download worker, the wishlist sync, the artist
/// monitor) reads it each pass, so revoking the capability or disabling an account parks that account's
/// queue at the next claim without deleting anything.
/// </summary>
public static class DownloadOwners
{
    /// <summary>
    /// The library owner first, always. In <see cref="StorageMode.Hosted"/> also every other account that
    /// is not disabled, is not the demo and may download (<see cref="Capability.DownloadMusic"/>, which an
    /// admin holds implicitly), in id order. In <see cref="StorageMode.Folders"/> nobody else is eligible,
    /// because a download there is built into the library owner's destination tree, and no query runs.
    /// </summary>
    public static async Task<IReadOnlyList<Guid>> EligibleAsync(
        MusicHoarderDbContext db, StorageMode storageMode, CancellationToken ct)
    {
        if (storageMode != StorageMode.Hosted)
            return [WellKnownUsers.OwnerId];

        var others = await db.Users
            .AsNoTracking()
            .Where(MayDownloadBesideLibraryOwner)
            .OrderBy(u => u.Id)
            .Select(u => u.Id)
            .ToListAsync(ct);
        return [WellKnownUsers.OwnerId, .. others];
    }

    /// <summary>
    /// Whether <paramref name="ownerId"/> is one of <see cref="EligibleAsync"/>'s accounts now. Asked again
    /// just before an account's requests are claimed, because a round can run for minutes after it read
    /// the list, and a revoke committed meanwhile must stop the next claim.
    /// </summary>
    public static async Task<bool> IsEligibleAsync(
        MusicHoarderDbContext db, StorageMode storageMode, Guid ownerId, CancellationToken ct)
    {
        if (LibraryOwner.Owns(ownerId))
            return true;
        if (storageMode != StorageMode.Hosted)
            return false;
        return await db.Users.Where(u => u.Id == ownerId).AnyAsync(MayDownloadBesideLibraryOwner, ct);
    }

    internal static readonly Expression<Func<User, bool>> MayDownloadBesideLibraryOwner = u =>
        u.Id != WellKnownUsers.OwnerId && u.Id != WellKnownUsers.DemoId
        && !u.IsDisabled && u.Role != UserRole.Demo
        && (u.Role == UserRole.Admin || (u.Capabilities & Capability.DownloadMusic) != 0);
}
