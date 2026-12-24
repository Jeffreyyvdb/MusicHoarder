namespace MusicHoarder.Api.Auth;

/// <summary>
/// What an account is allowed to do, independent of its <see cref="UserRole"/>. Stored as an int
/// on <c>Users.Capabilities</c> and projected onto <see cref="CurrentUser"/> by
/// <see cref="Middleware.AuthenticationMiddleware"/>.
///
/// <para>
/// Read the effective set through <see cref="CurrentUser.Can"/>, never the raw column: an
/// <see cref="UserRole.Admin"/> always has every flag regardless of what is stored, which is what
/// keeps the seeded admin row (<c>Capabilities = 0</c> from the column default) working and makes
/// it impossible for an admin to lock themselves out through the toggle UI.
/// </para>
///
/// <para>
/// Values are persisted, so they must never be renumbered. Add new flags at the next free bit.
/// </para>
/// </summary>
[Flags]
public enum Capability
{
    None = 0,

    /// <summary>
    /// May ask for music and manage their own wishlist: paste a link, subscribe to a Deezer, YouTube
    /// or archived Spotify playlist, add from the catalog search, follow an artist, get an album.
    ///
    /// <para>
    /// A holder's requests are fetched into their own library (<see cref="Persistence.DownloadOwners"/>),
    /// which needs hosted storage: with a shared destination folder every request write is refused
    /// (<see cref="Wishlist.MemberRequests.CanBeStored"/>). The request routes carry
    /// <c>RequireMusicRequest()</c> or <c>RequireCapability(DownloadMusic)</c>, and each write has its
    /// rule in <see cref="Middleware.MemberWriteGuardMiddleware"/>. What stays the admin's on those
    /// surfaces: the download trigger, album completion, the catalog's full-song audition, the
    /// artist catalog link, and everything read through the library owner's Spotify account.
    /// </para>
    /// </summary>
    DownloadMusic = 1 << 0,

    /// <summary>
    /// May like tracks and record plays. For a member these writes land in
    /// <see cref="Persistence.UserSongState"/>, never on the granting admin's song row.
    /// </summary>
    TrackListening = 1 << 1,

    /// <summary>May re-share music that was granted to them.</summary>
    ManageOwnShares = 1 << 2,

    /// <summary>
    /// Full instance rights. Held implicitly by every <see cref="UserRole.Admin"/>; granting it to
    /// a member is done by promoting the role, not by setting the bit alone, and only in folder mode.
    /// </summary>
    Administer = 1 << 3,
}

public static class CapabilityDefaults
{
    /// <summary>Every defined flag. What an <see cref="UserRole.Admin"/> effectively holds.</summary>
    public const Capability All =
        Capability.DownloadMusic
        | Capability.TrackListening
        | Capability.ManageOwnShares
        | Capability.Administer;

    /// <summary>
    /// What a freshly invited member starts with. Listening only — everything else is an explicit
    /// admin decision. Matches the backfill applied to pre-existing rows by the
    /// <c>AddUserCapabilities</c> migration, so invited-before and invited-after members behave
    /// the same.
    /// </summary>
    public const Capability NewMember = Capability.TrackListening;

    /// <summary>
    /// What an account may really do. Only the role makes an administrator: it holds every flag whatever
    /// its column says, and a stored <see cref="Capability.Administer"/> on any other account counts for
    /// nothing. So a permission change that crosses a demotion cannot leave administrator rights behind.
    /// </summary>
    public static Capability Effective(UserRole role, Capability stored) =>
        role == UserRole.Admin ? All : stored & ~Capability.Administer;
}
