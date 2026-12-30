using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Artwork;

/// <summary>One cover the sweep or the builder wrote, as the upgrade pass reads it back.</summary>
public readonly record struct CoverWriteRecord(long Id, string Folder, DateTime WrittenAtUtc, string? NewValue);

/// <summary>
/// What the external cover art sweep selects and when it retries, in one place so the Background work page
/// counts the same folders the sweep would work on.
/// </summary>
public static class CoverArtSweepRules
{
    public const string CoverArtArchiveSource = "fetched:coverartarchive";

    /// <summary>
    /// The library owner's built, real tracks: the sweep writes into the destination tree, which is theirs.
    /// Unreleased folders mix unrelated singles, so one album cover would be wrong there.
    /// </summary>
    public static IQueryable<SongMetadata> WhereBuiltForCoverSweep(this IQueryable<SongMetadata> songs)
        => songs
            .OnlyLibraryOwner()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic
                && !s.IsUnreleased
                && s.LibraryBuildStatus == LibraryBuildStatus.Done
                && s.DestinationPath != null
                && s.SourcePath != null);

    /// <summary>A folder with no cover on disk is worked on when it was never tried or its cooldown has passed.</summary>
    public static bool IsMissingFolderDue(AlbumCoverFetchAttempt? attempt, DateTime now)
        => attempt is null
            || attempt.Status is AlbumCoverFetchStatus.UpgradeNotFound or AlbumCoverFetchStatus.UpgradeFailed
            || (attempt.NextRetryAfterUtc is not null && attempt.NextRetryAfterUtc <= now);

    /// <summary>The same for a folder whose Cover Art Archive cover is a candidate for a Spotify one.</summary>
    public static bool IsUpgradeDue(AlbumCoverFetchAttempt? attempt, DateTime now)
        => attempt is null
            || attempt.Status is AlbumCoverFetchStatus.NotFound or AlbumCoverFetchStatus.Failed
            || (attempt.NextRetryAfterUtc is not null && attempt.NextRetryAfterUtc <= now);

    /// <summary>
    /// Existing Cover Art Archive covers are replaced with Spotify's when Spotify covers are on and either
    /// the archive is off or Spotify outranks it. Without a registry, the option decides.
    /// </summary>
    public static async Task<bool> SpotifyReplacesArchiveCoversAsync(
        IProviderRegistry? providerRegistry, MusicEnricherOptions options, CancellationToken ct)
        => providerRegistry is not null
            ? await providerRegistry.IsEnabledAsync(ProviderModuleIds.CoverSpotify, ct)
                && (!await providerRegistry.IsEnabledAsync(ProviderModuleIds.CoverArtArchive, ct)
                    || await providerRegistry.GetPriorityAsync(ProviderModuleIds.CoverSpotify, ct)
                        < await providerRegistry.GetPriorityAsync(ProviderModuleIds.CoverArtArchive, ct))
            : options.EnableSpotifyCovers;

    /// <summary>Folders whose newest cover write came from the Cover Art Archive, the ones Spotify may replace.</summary>
    public static HashSet<string> CoverArtArchiveFolders(IEnumerable<CoverWriteRecord> writes)
        => writes
            .GroupBy(w => w.Folder, StringComparer.Ordinal)
            .Where(g =>
            {
                var latest = g.OrderByDescending(w => w.WrittenAtUtc).ThenByDescending(w => w.Id).First();
                return string.Equals(latest.NewValue, CoverArtArchiveSource, StringComparison.OrdinalIgnoreCase);
            })
            .Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);
}
