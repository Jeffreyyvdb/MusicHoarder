using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Scanner;

public record DuplicateDetectionResult(
    int GroupsFound,
    int DuplicatesFlagged,
    int DuplicatesCleared,
    int SuspectedPairs,
    TimeSpan Duration);

public interface IDuplicateDetectionService
{
    Task<DuplicateDetectionResult> DetectDuplicatesAsync(CancellationToken ct = default);

    /// <summary>
    /// Computes a quality score for a song. Codec tier dominates (lossless always beats lossy);
    /// bitrate breaks ties within a tier. Ties are broken by file size (larger = higher quality).
    /// </summary>
    static int QualityScore(SongMetadata song) => AudioQuality.Score(song);

    /// <summary>
    /// Keeper election for a duplicate cluster, shared by detection and the duplicates endpoint. A
    /// user-pinned keeper always wins; otherwise quality first, then metadata trustworthiness (a
    /// Matched copy carries verified tags, while an unmatched twin may be a mislabeled file), then
    /// keep-the-built-copy (flagging it would orphan its destination file and rebuild the same
    /// audio under a new name).
    /// </summary>
    static List<SongMetadata> RankKeeperFirst(IEnumerable<SongMetadata> cluster) => cluster
        .OrderByDescending(s => s.DuplicateKeeperPinnedAtUtc ?? DateTime.MinValue)
        .ThenByDescending(QualityScore)
        .ThenByDescending(s => s.EnrichmentStatus == EnrichmentStatus.Matched)
        .ThenByDescending(s => s.LibraryBuildStatus == LibraryBuildStatus.Done && (s.DestinationPath != null || s.AudioAssetId != null))
        .ThenByDescending(s => s.FileSizeBytes)
        .ThenBy(s => s.Id)
        .ToList();
}

/// <summary>
/// Finds duplicate songs per owner and persists the evidence as pairwise
/// <see cref="SongDuplicateLink"/> rows. Candidates come from
/// <see cref="DuplicateCandidateGenerator"/> (exact fingerprint equality, shared AcoustID/ISRC
/// identifiers, normalized artist+title blocking) and are confirmed or rejected by
/// <see cref="DuplicatePairConfirmer"/> (decoded Chromaprint similarity); this service owns the
/// per-owner sweep, the link upserts, and the projection of <em>Confirmed</em> clusters onto
/// <see cref="SongMetadata.IsDuplicate"/>. Suspected pairs surface in the UI only, so a fuzzy
/// metadata guess can never silently drop a file from the build.
/// </summary>
public class DuplicateDetectionService(
    IServiceScopeFactory scopeFactory,
    DuplicateCandidateGenerator candidateGenerator,
    DuplicatePairConfirmer pairConfirmer,
    IOptionsMonitor<MusicEnricherOptions> options,
    ILogger<DuplicateDetectionService> logger) : IDuplicateDetectionService
{
    /// <summary>
    /// Every song column read across candidate generation, pair confirmation, keeper ranking,
    /// audio quality scoring, and duplicate flag diffing. Loaded untracked in phase one; only
    /// rows whose duplicate flags actually change are reloaded as tracked entities in phase two.
    /// </summary>
    internal static readonly SongColumnSet DetectColumns = new(
        nameof(SongMetadata.Id),
        nameof(SongMetadata.OwnerUserId),
        nameof(SongMetadata.Fingerprint),
        nameof(SongMetadata.AcoustIdTrackId),
        nameof(SongMetadata.Isrc),
        nameof(SongMetadata.Artist),
        nameof(SongMetadata.Title),
        nameof(SongMetadata.DurationSeconds),
        nameof(SongMetadata.DuplicateKeeperPinnedAtUtc),
        nameof(SongMetadata.Extension),
        nameof(SongMetadata.Bitrate),
        nameof(SongMetadata.EnrichmentStatus),
        nameof(SongMetadata.LibraryBuildStatus),
        nameof(SongMetadata.DestinationPath),
        nameof(SongMetadata.AudioAssetId),
        nameof(SongMetadata.FileSizeBytes),
        nameof(SongMetadata.IsDuplicate),
        nameof(SongMetadata.DuplicateOfId),
        nameof(SongMetadata.DuplicateFlaggedBy));

    public async Task<DuplicateDetectionResult> DetectDuplicatesAsync(CancellationToken ct = default)
    {
        var startedAt = DateTime.UtcNow;
        var opts = options.CurrentValue;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var songs = await db.Songs
            .IgnoreQueryFilters()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic)
            .ExcludingDemoTenant()
            // An upgrade's provisional row is the same recording as its target by design, and the merge
            // sweep hard-deletes it; a link to it would outlive it by one save at most.
            .ExcludingUpgradeProvisionals(db.UpgradeRequests.IgnoreQueryFilters())
            .OrderBy(s => s.Id)
            .WithOnly(db, DetectColumns)
            .ToListAsync(ct);

        var allLinks = await db.SongDuplicateLinks
            .IgnoreQueryFilters()
            .ToListAsync(ct);

        var linksByOwner = allLinks
            .GroupBy(l => l.OwnerUserId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var linksChanged = false;
        var referencedSongIds = new HashSet<int>();

        // Owners whose every song vanished still have link rows; their Active links are all stale.
        var ownersWithSongs = songs.Select(s => s.OwnerUserId).ToHashSet();
        foreach (var (owner, ownerLinks) in linksByOwner)
        {
            if (!ownersWithSongs.Contains(owner))
            {
                var staleLinks = ownerLinks.Where(l => l.Status == DuplicateLinkStatus.Active).ToList();
                if (staleLinks.Count > 0)
                {
                    db.SongDuplicateLinks.RemoveRange(staleLinks);
                    linksChanged = true;
                    foreach (var link in staleLinks)
                    {
                        referencedSongIds.Add(link.SongIdLow);
                        referencedSongIds.Add(link.SongIdHigh);
                    }
                }
            }
        }

        var groupsFound = 0;
        var duplicatesFlagged = 0;
        var duplicatesCleared = 0;
        var suspectedPairs = 0;
        var plannedFlagChanges = new Dictionary<int, SongFlagChange>();

        foreach (var ownerGroup in songs.GroupBy(s => s.OwnerUserId))
        {
            ct.ThrowIfCancellationRequested();

            var outcome = ProcessOwner(
                db,
                ownerGroup.Key,
                ownerGroup.ToList(),
                linksByOwner.GetValueOrDefault(ownerGroup.Key) ?? [],
                opts,
                plannedFlagChanges,
                referencedSongIds);

            groupsFound += outcome.Groups;
            duplicatesFlagged += outcome.Flagged;
            duplicatesCleared += outcome.Cleared;
            suspectedPairs += outcome.Suspected;
            linksChanged |= outcome.LinksChanged;
        }

        if (plannedFlagChanges.Count > 0)
        {
            var changedIds = plannedFlagChanges.Keys.ToList();
            var trackedSongs = await db.Songs
                .IgnoreQueryFilters()
                .Where(s => changedIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, ct);

            if (trackedSongs.Count != plannedFlagChanges.Count)
            {
                db.ChangeTracker.Clear();
                logger.LogInformation("Duplicate detection skipped: a song was deleted while it ran; the next run re-detects");
                return new DuplicateDetectionResult(0, 0, 0, 0, DateTime.UtcNow - startedAt);
            }

            foreach (var change in plannedFlagChanges.Values)
            {
                var song = trackedSongs[change.SongId];
                if (change.IsDuplicate)
                    song.MarkAsDuplicate(change.DuplicateOfId!.Value, change.DuplicateFlaggedBy);
                else
                    song.ClearDuplicate();

                referencedSongIds.Add(change.SongId);
                if (change.DuplicateOfId is int duplicateOfId)
                    referencedSongIds.Add(duplicateOfId);
            }
        }

        if ((linksChanged || plannedFlagChanges.Count > 0)
            && !await db.TrySaveUnlessSongsDeletedAsync(referencedSongIds.ToList(), ct))
        {
            // A song was hard-deleted while this pass ran (an upgrade merge); the next pass re-detects.
            logger.LogInformation("Duplicate detection skipped: a song was deleted while it ran; the next run re-detects");
            return new DuplicateDetectionResult(0, 0, 0, 0, DateTime.UtcNow - startedAt);
        }

        var duration = DateTime.UtcNow - startedAt;

        logger.LogInformation(
            "Duplicate detection complete: {Groups} confirmed groups, {Flagged} flagged, {Cleared} cleared, {Suspected} suspected pairs, Duration={Duration:F1}s",
            groupsFound, duplicatesFlagged, duplicatesCleared, suspectedPairs, duration.TotalSeconds);

        return new DuplicateDetectionResult(groupsFound, duplicatesFlagged, duplicatesCleared, suspectedPairs, duration);
    }

    private sealed record SongFlagChange(
        int SongId,
        bool IsDuplicate,
        int? DuplicateOfId,
        DuplicateFlagOwner DuplicateFlaggedBy);

    private sealed record OwnerOutcome(int Groups, int Flagged, int Cleared, int Suspected, bool LinksChanged);

    private OwnerOutcome ProcessOwner(
        MusicHoarderDbContext db,
        Guid ownerId,
        List<SongMetadata> ownerSongs,
        List<SongDuplicateLink> existingLinks,
        MusicEnricherOptions opts,
        Dictionary<int, SongFlagChange> plannedFlagChanges,
        HashSet<int> referencedSongIds)
    {
        var byId = ownerSongs.ToDictionary(s => s.Id);
        var candidates = candidateGenerator.Generate(ownerId, ownerSongs, opts);
        var verdicts = pairConfirmer.Confirm(candidates, byId, opts);

        // --- Upsert links (never touch Dismissed rows; drop Active rows no longer detected) ---
        var existingByPair = existingLinks.ToDictionary(l => SongIdPair.Of(l));
        var linksChanged = false;

        foreach (var (pair, verdict) in verdicts)
        {
            if (existingByPair.TryGetValue(pair, out var link))
            {
                if (link.Status == DuplicateLinkStatus.Dismissed)
                    continue;
                if (link.Reasons != verdict.Reasons
                    || link.Confidence != verdict.Confidence
                    || !Nullable.Equals(link.Similarity, verdict.Similarity))
                {
                    link.Reasons = verdict.Reasons;
                    link.Confidence = verdict.Confidence;
                    link.Similarity = verdict.Similarity;
                    linksChanged = true;
                    referencedSongIds.Add(pair.Low);
                    referencedSongIds.Add(pair.High);
                }
            }
            else
            {
                db.SongDuplicateLinks.Add(new SongDuplicateLink
                {
                    OwnerUserId = ownerId,
                    SongIdLow = pair.Low,
                    SongIdHigh = pair.High,
                    Reasons = verdict.Reasons,
                    Confidence = verdict.Confidence,
                    Similarity = verdict.Similarity,
                    Status = DuplicateLinkStatus.Active,
                    DetectedAtUtc = DateTime.UtcNow,
                });
                linksChanged = true;
                referencedSongIds.Add(pair.Low);
                referencedSongIds.Add(pair.High);
            }
        }

        foreach (var link in existingLinks)
        {
            if (link.Status == DuplicateLinkStatus.Active && !verdicts.ContainsKey(SongIdPair.Of(link)))
            {
                db.SongDuplicateLinks.Remove(link);
                linksChanged = true;
                referencedSongIds.Add(link.SongIdLow);
                referencedSongIds.Add(link.SongIdHigh);
            }
        }

        // --- Project Confirmed clusters onto IsDuplicate via union-find + keeper election ---
        var unionFind = new SongIdUnionFind();
        foreach (var (pair, verdict) in verdicts)
        {
            if (verdict.Confidence != DuplicateConfidence.Confirmed)
                continue;
            if (existingByPair.TryGetValue(pair, out var link) && link.Status == DuplicateLinkStatus.Dismissed)
                continue;
            unionFind.Union(pair.Low, pair.High);
        }

        var clusters = unionFind.Clusters()
            .Select(ids => ids.Select(id => byId[id]).ToList())
            .Where(members => members.Count > 1)
            .ToList();

        var flagged = 0;
        var cleared = 0;
        var currentDuplicateIds = new HashSet<int>();

        // Detection writes only flags that are absent or its own: the library builder's path and
        // track-position collision flags are its to set and clear, never this run's.
        static bool OwnedByDetection(SongMetadata song)
            => song.IsDuplicate && song.DuplicateFlaggedBy == DuplicateFlagOwner.Detection;

        foreach (var cluster in clusters)
        {
            var ranked = IDuplicateDetectionService.RankKeeperFirst(cluster);
            var best = ranked[0];

            if (OwnedByDetection(best))
            {
                plannedFlagChanges[best.Id] = new SongFlagChange(best.Id, false, null, DuplicateFlagOwner.Detection);
                cleared++;
            }

            for (var i = 1; i < ranked.Count; i++)
            {
                var dup = ranked[i];
                currentDuplicateIds.Add(dup.Id);

                if (dup.IsDuplicate && dup.DuplicateFlaggedBy != DuplicateFlagOwner.Detection)
                    continue;

                if (!dup.IsDuplicate || dup.DuplicateOfId != best.Id)
                {
                    plannedFlagChanges[dup.Id] = new SongFlagChange(dup.Id, true, best.Id, DuplicateFlagOwner.Detection);
                    flagged++;
                }
            }
        }

        foreach (var song in ownerSongs.Where(s => OwnedByDetection(s) && !currentDuplicateIds.Contains(s.Id) && !plannedFlagChanges.ContainsKey(s.Id)))
        {
            plannedFlagChanges[song.Id] = new SongFlagChange(song.Id, false, null, DuplicateFlagOwner.Detection);
            cleared++;
        }

        // A builder flag outlives the song it lost to; without a live winner this copy is the song. The next
        // build flags it again if its place is still taken.
        foreach (var song in ownerSongs.Where(s => s.IsDuplicate && s.DuplicateFlaggedBy == DuplicateFlagOwner.LibraryBuilder
            && !plannedFlagChanges.ContainsKey(s.Id)
            && (s.DuplicateOfId is not { } winnerId || !byId.ContainsKey(winnerId))))
        {
            plannedFlagChanges[song.Id] = new SongFlagChange(song.Id, false, null, DuplicateFlagOwner.LibraryBuilder);
            cleared++;
        }

        var suspected = verdicts.Count(v => v.Value.Confidence == DuplicateConfidence.Suspected);
        return new OwnerOutcome(clusters.Count, flagged, cleared, suspected, linksChanged);
    }
}
