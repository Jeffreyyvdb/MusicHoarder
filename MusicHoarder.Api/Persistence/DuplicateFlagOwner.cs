namespace MusicHoarder.Api.Persistence;

/// <summary>
/// Who set <see cref="SongMetadata.IsDuplicate"/>. The numbers are stored; never move them.
/// </summary>
public enum DuplicateFlagOwner
{
    /// <summary>
    /// Duplicate detection's audio-confirmed clusters, or a person resolving a group. Rows flagged
    /// before the owner was recorded read as this too, so detection may clear one of the builder's
    /// old flags once, and the next build sets it again under its own name.
    /// </summary>
    Detection = 0,

    /// <summary>The library builder: two rows resolving to one destination path or album track position.</summary>
    LibraryBuilder = 1,
}
