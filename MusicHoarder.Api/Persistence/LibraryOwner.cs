using MusicHoarder.Api.Auth;

namespace MusicHoarder.Api.Persistence;

/// <summary>
/// The one place that expresses "the library owner's rows only", beside
/// <see cref="DemoTenantQueryExtensions"/>. The library owner is <see cref="WellKnownUsers.OwnerId"/>: the
/// account whose library fills the destination tree, mirrors to Navidrome and instance sync, and pays for AI
/// grading and transcription. Other accounts may own song rows too, so every sweep that spends that money,
/// writes into that tree, feeds that account's Inbox or mirrors its taste outward selects through this.
/// </summary>
/// <remarks>
/// Keyed on the owner id, never on a role: a member can be promoted to Admin and then owns a library of
/// their own, which none of these paths may touch. The clause implies the demo exclusion.
/// </remarks>
public static class LibraryOwner
{
    public static bool Owns(Guid ownerUserId) => ownerUserId == WellKnownUsers.OwnerId;

    public static IQueryable<SongMetadata> OnlyLibraryOwner(this IQueryable<SongMetadata> songs) =>
        songs.Where(s => s.OwnerUserId == WellKnownUsers.OwnerId);

    public static IQueryable<SongQualityGrade> OnlyLibraryOwner(this IQueryable<SongQualityGrade> grades) =>
        grades.Where(g => g.OwnerUserId == WellKnownUsers.OwnerId);
}
