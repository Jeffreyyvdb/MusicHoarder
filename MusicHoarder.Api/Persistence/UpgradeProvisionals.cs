using Microsoft.EntityFrameworkCore;

namespace MusicHoarder.Api.Persistence;

/// <summary>
/// The transient row a quality upgrade's download is scanned as: its <see cref="SongMetadata.SourcePath"/>
/// is the <see cref="UpgradeRequest.DownloadedFilePath"/> of an
/// <see cref="UpgradeRequestStatus.AwaitingIngest"/> request of the same owner. It exists only for the
/// merge sweep (<c>UpgradeMergeService</c>) to fingerprint and verify, which then hard-deletes it, on a
/// merge and on a rejection alike. So no stage past fingerprinting may start work on it: enrichment,
/// duplicate detection and the build all hold it out, or their saves land after the delete and fail
/// on the foreign keys of rows they add for it.
/// </summary>
public static class UpgradeProvisionals
{
    /// <summary>The songs that are not an in-flight upgrade's provisional row.</summary>
    public static IQueryable<SongMetadata> ExcludingUpgradeProvisionals(
        this IQueryable<SongMetadata> songs, IQueryable<UpgradeRequest> upgradeRequests)
        => songs.Where(s => !upgradeRequests.Any(r =>
            r.Status == UpgradeRequestStatus.AwaitingIngest
            && r.OwnerUserId == s.OwnerUserId
            && r.DownloadedFilePath == s.SourcePath));

    /// <summary>The songs that are an in-flight upgrade's provisional row.</summary>
    public static IQueryable<SongMetadata> OnlyUpgradeProvisionals(
        this IQueryable<SongMetadata> songs, IQueryable<UpgradeRequest> upgradeRequests)
        => songs.Where(s => upgradeRequests.Any(r =>
            r.Status == UpgradeRequestStatus.AwaitingIngest
            && r.OwnerUserId == s.OwnerUserId
            && r.DownloadedFilePath == s.SourcePath));

    /// <summary>True when <paramref name="song"/> is an in-flight upgrade's provisional row.</summary>
    public static Task<bool> HoldProvisionalAsync(
        this IQueryable<UpgradeRequest> upgradeRequests, SongMetadata song, CancellationToken ct)
        => upgradeRequests.AnyAsync(r =>
            r.Status == UpgradeRequestStatus.AwaitingIngest
            && r.OwnerUserId == song.OwnerUserId
            && r.DownloadedFilePath == song.SourcePath, ct);
}
