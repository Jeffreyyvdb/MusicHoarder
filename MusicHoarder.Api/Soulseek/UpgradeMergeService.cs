using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Soulseek;

/// <summary>
/// Completes quality upgrades: once the pipeline has scanned + fingerprinted a downloaded candidate
/// (its provisional row exists at <see cref="UpgradeRequest.DownloadedFilePath"/> with a
/// fingerprint), verify against REAL file facts — advertised bitrates lie — and swap it into the
/// target row via <see cref="SongMetadata.ApplySourceUpgrade"/>: the target keeps its Id,
/// enrichment, and lyrics; only the file identity and fingerprint change. The provisional row is
/// hard-deleted (it's transient, pre-enrichment — and the (OwnerUserId, SourcePath) unique index
/// forbids two rows on the handed-over path). The re-queued build then swaps the destination file,
/// and the post-build sync hook propagates the upgrade to the remote instance.
/// </summary>
public class UpgradeMergeService(
    MusicHoarderDbContext db,
    JobManager jobManager,
    IOwnerLookupService ownerLookup,
    MusicVideoChannel musicVideoChannel,
    ILibraryDestinationCleaner destinationCleaner,
    IOptionsMonitor<SlskdOptions> slskdOptions,
    IOptionsMonitor<MusicEnricherOptions> enricherOptions,
    Assets.AudioAssetRegistry assetRegistry,
    ILogger<UpgradeMergeService> logger)
{
    /// <summary>Processes every AwaitingIngest request whose provisional row is ready. Returns how
    /// many requests reached a terminal state this pass.</summary>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        // IgnoreQueryFilters: background scope → the tenant filter resolves to Guid.Empty and would
        // hide the owner's rows. Owner scoping is explicit below.
        var pending = await db.UpgradeRequests
            .IgnoreQueryFilters()
            .Include(r => r.Song)
            .Where(r => r.OwnerUserId == ownerLookup.OwnerUserId
                && r.Status == UpgradeRequestStatus.AwaitingIngest)
            .OrderBy(r => r.Id)
            .ToListAsync(ct);

        var terminal = 0;
        foreach (var request in pending)
        {
            ct.ThrowIfCancellationRequested();
            if (await TryMergeAsync(request, ct))
                terminal++;
        }
        return terminal;
    }

    /// <summary>True when the request reached a terminal state (merged or failed); false = not ready yet.</summary>
    internal async Task<bool> TryMergeAsync(UpgradeRequest request, CancellationToken ct)
    {
        var target = request.Song;
        var downloadedPath = request.DownloadedFilePath;
        if (target is null || string.IsNullOrEmpty(downloadedPath))
        {
            request.MarkTerminal(UpgradeRequestStatus.Failed, "request lost its song or downloaded file path");
            await db.SaveChangesAsync(ct);
            return true;
        }

        var provisional = await db.Songs
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(s => s.OwnerUserId == request.OwnerUserId
                && s.SourcePath == downloadedPath && s.DeletedAtUtc == null, ct);

        if (provisional is null)
        {
            // Not scanned yet — unless the file itself vanished, in which case the request is dead.
            if (!File.Exists(downloadedPath))
            {
                request.MarkTerminal(UpgradeRequestStatus.Failed, "downloaded file disappeared before ingest");
                await db.SaveChangesAsync(ct);
                return true;
            }
            return false;
        }

        if (string.IsNullOrEmpty(provisional.Fingerprint))
            return false; // fingerprint stage hasn't run yet

        if (target.IsDeleted)
        {
            await AbortMergeAsync(request, provisional, downloadedPath, "target song was deleted mid-upgrade", ct);
            return true;
        }

        // Verify with real file facts. Duration must agree (same recording), quality must actually
        // improve — a peer advertising 900 kbps FLAC that fingerprints as a 96 kbps transcode fails here.
        if (!DurationsAgree(provisional, target))
        {
            await AbortMergeAsync(request, provisional, downloadedPath,
                $"duration mismatch (downloaded {provisional.DurationSeconds}s vs target {target.DurationSeconds}s)", ct);
            return true;
        }

        // Same-recording check: a peer can send a different track of similar length, which the duration
        // gate alone can't catch. Compare the acoustic fingerprints (the downloaded file's, freshly
        // computed by the pipeline, vs the target's). Fail-OPEN: a missing/undecodable fingerprint or a
        // disabled threshold skips the gate rather than blocking a legitimate upgrade on a tooling gap.
        var minSimilarity = enricherOptions.CurrentValue.QualityUpgradeFingerprintMinSimilarity;
        if (minSimilarity > 0)
        {
            var similarity = Audio.ChromaprintComparer.Similarity(provisional.Fingerprint, target.Fingerprint);
            if (similarity is { } sim && sim < minSimilarity)
            {
                await AbortMergeAsync(request, provisional, downloadedPath,
                    $"downloaded file is a different recording (fingerprint similarity {sim:F3} < {minSimilarity:F3})", ct);
                return true;
            }
            if (similarity is { } ok)
                logger.LogInformation("Upgrade fingerprint check passed for song {SongId}: similarity {Similarity:F3}",
                    target.Id, ok);
        }

        // An explicit original only has to match the tier: the worker proved it explicit before ingest.
        var isExplicitSwap = request.Goal == UpgradeGoal.ExplicitEdition;
        var provisionalScore = AudioQuality.Score(provisional);
        var targetScore = AudioQuality.Score(target);
        if ((!isExplicitSwap && provisionalScore <= targetScore)
            || AudioQuality.TierFor(provisional.Extension) < AudioQuality.TierFor(target.Extension))
        {
            await AbortMergeAsync(request, provisional, downloadedPath,
                $"downloaded file is not actually better (score {provisionalScore} vs {targetScore})", ct);
            return true;
        }

        // "Keep" can be chosen while the replacement waits here, and the swap deletes the file it is about.
        if (isExplicitSwap && await db.CleanEditChecks.IgnoreQueryFilters()
                .AnyAsync(c => c.SongId == target.Id && c.KeptClean, ct))
        {
            await AbortMergeAsync(request, provisional, downloadedPath, "the clean edit was marked as kept", ct);
            return true;
        }

        // Capture facts, then free the SourcePath by deleting the provisional row FIRST (separate
        // SaveChanges — EF's statement ordering must not race the unique index). A crash between the
        // two saves just re-creates the provisional on the next scan and the merge re-runs.
        var facts = new
        {
            provisional.SourcePath,
            provisional.FileSizeBytes,
            provisional.FileName,
            provisional.Extension,
            provisional.LastModifiedUtc,
            provisional.Bitrate,
            provisional.Fingerprint,
            provisional.DurationSeconds,
            provisional.DurationMs,
        };
        // If the pipeline raced us and already built the provisional (fingerprint → enrich → build
        // can complete between sweeps), its destination copy would be orphaned by the row delete.
        await ReleaseProvisionalDestinationAsync(provisional, ct);
        db.Songs.Remove(provisional);
        await db.SaveChangesAsync(ct);

        // The file swap holds the claim adoption links under, so the two cannot interleave.
        string oldSourcePath;
        SongMusicVideo? musicVideo;
        using (await Assets.AudioAssetRegistry.ClaimAsync(ct))
        {
            oldSourcePath = target.SourcePath;
            target.ApplySourceUpgrade(
                facts.SourcePath, facts.FileSizeBytes, facts.FileName, facts.Extension,
                facts.LastModifiedUtc, facts.Bitrate, facts.Fingerprint,
                facts.DurationSeconds, facts.DurationMs);
            // The duplicate flags referenced the old fingerprint pairing; the next dedup run recomputes.
            if (target.IsDuplicate)
                target.ClearDuplicate();
            target.ResetLibraryBuild();
            // ApplySourceUpgrade clears the asset link; write it even when it already reads null here,
            // so a link adoption saved since this row was loaded cannot outlive the file it was hashed from.
            db.Entry(target).Property(s => s.AudioAssetId).IsModified = true;
            // The song's audio is now a different recording, so any music-video sync offset — including a
            // Manual one, which was nudged against the OLD audio — is stale. Reset and re-align against
            // the fingerprint ApplySourceUpgrade just installed.
            musicVideo = await db.SongMusicVideos
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(v => v.SongId == target.Id && v.PurgedAtUtc == null, ct);
            if (musicVideo is not null)
            {
                musicVideo.SyncOffsetMs = 0;
                musicVideo.SyncSource = MusicVideoSyncSource.Unaligned;
                musicVideo.SyncConfidence = null;
            }
            // The verdict was about the file that is going away; the next check writes the new file's.
            if (isExplicitSwap)
                db.CleanEditChecks.RemoveRange(await db.CleanEditChecks
                    .IgnoreQueryFilters().Where(c => c.SongId == target.Id).ToListAsync(ct));
            await WishlistDownloadProcessor.FollowMovedSongAsync(db, target, oldSourcePath, ct);
            request.MarkTerminal(UpgradeRequestStatus.Completed);
            await db.SaveChangesAsync(ct);
        }
        if (musicVideo is not null)
            musicVideoChannel.Enqueue(new MusicVideoWorkItem(target.Id, MusicVideoWorkKind.Align));

        await DeleteOldSourceFileAsync(oldSourcePath, target.Id, ct);

        if (jobManager.TryStartJobUnlessPaused(JobType.Build, out var jobId))
            logger.LogInformation("Upgrade merge triggered build {JobId}", jobId);
        logger.LogInformation(
            "Upgrade complete for song {SongId} '{Artist} - {Title}': {OldExt} score {OldScore} → {NewExt} score {NewScore}",
            target.Id, LogSanitizer.ForLog(target.Artist), LogSanitizer.ForLog(target.Title),
            Path.GetExtension(oldSourcePath), targetScore, facts.Extension, provisionalScore);
        return true;
    }

    private async Task AbortMergeAsync(
        UpgradeRequest request, SongMetadata provisional, string downloadedPath, string reason, CancellationToken ct)
    {
        await ReleaseProvisionalDestinationAsync(provisional, ct);
        db.Songs.Remove(provisional);
        request.MarkTerminal(UpgradeRequestStatus.Failed, reason);
        await db.SaveChangesAsync(ct);
        await DeleteUnlessSharedAsync(downloadedPath, provisional.Id, "rejected upgrade download", ct);
        logger.LogInformation("Upgrade for song {SongId} aborted: {Reason}", request.SongId, reason);
    }

    /// <summary>
    /// Removes the provisional row's destination copy — but only when the file is really orphaned.
    /// The build query holds a provisional out while its request awaits ingest, yet a copy that did
    /// get built resolves to the same destination as the recording it duplicates, which is often the
    /// exact path another live row already holds (an .opus target's FLAC sibling): the builder's path
    /// guard lets the better copy take that file and retires the occupant as its duplicate. That row
    /// still references the path, so deleting it here destroyed the occupant's file (the row stayed
    /// Done, its flag dangling at a hard-deleted winner until the dedup sweep cleared it). Any live row
    /// that references the path — as its destination, or as the previous one its rebuild is about to
    /// prune — keeps the file; what the provisional did to it is undone instead. Deletion of a truly
    /// orphaned copy goes through the destination cleaner so the managed-root guard applies.
    /// </summary>
    private async Task ReleaseProvisionalDestinationAsync(SongMetadata provisional, CancellationToken ct)
    {
        var destinationPath = provisional.DestinationPath;
        if (string.IsNullOrEmpty(destinationPath))
            return;

        var owners = await db.Songs
            .IgnoreQueryFilters()
            .Where(s => s.Id != provisional.Id && s.DeletedAtUtc == null
                && (s.DestinationPath == destinationPath || s.PreviousDestinationPath == destinationPath))
            .ToListAsync(ct);
        if (owners.Count > 0)
        {
            foreach (var owner in owners)
            {
                // The provisional is about to be hard-deleted, so a duplicate flag pointing at it would
                // dangle; and if it actually built, the file now holds the download's bytes — re-copy
                // the owner from its own source so the row describes the file again.
                if (owner.DuplicateOfId == provisional.Id)
                    owner.ClearDuplicate();
                if (provisional.LibraryBuildStatus == LibraryBuildStatus.Done
                    && owner.DestinationPath == destinationPath)
                    owner.RequeueForRetag();
            }
            logger.LogWarning(
                "Keeping {Path}: provisional row {ProvisionalId} resolved to it, but song(s) {OwnerIds} still reference it",
                LogSanitizer.ForLog(destinationPath), provisional.Id, string.Join(",", owners.Select(o => o.Id)));
            return;
        }

        using var claim = await Assets.AudioAssetRegistry.ClaimAsync(ct);
        if (!await assetRegistry.TryPurgeForSongAsync(db, destinationPath, provisional.Id, ct))
            return;
        await db.SaveChangesAsync(ct);
        try
        {
            destinationCleaner.DeleteManagedPathAndPrune(destinationPath, enricherOptions.CurrentValue.DestinationDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Failed to delete provisional row's destination file {Path}",
                LogSanitizer.ForLog(destinationPath));
        }
    }

    private static bool DurationsAgree(SongMetadata a, SongMetadata b)
    {
        // Unknown durations can't veto; when both sides know, they must agree within tolerance.
        var aSec = a.DurationSeconds ?? (a.DurationMs is { } ams ? ams / 1000 : (int?)null);
        var bSec = b.DurationSeconds ?? (b.DurationMs is { } bms ? bms / 1000 : (int?)null);
        if (aSec is null || bSec is null)
            return true;
        return Math.Abs(aSec.Value - bSec.Value) <= 10;
    }

    /// <summary>
    /// The replaced source file is deleted only when it lives under a writable managed directory
    /// (the download staging dir or the synced-source dir). Files in the read-only source library
    /// are left in place — the scanner will re-index them as a new row (accepted v1 behavior; the
    /// builder's position guard prevents a destination collision). An asset's file is never deleted
    /// here either: other songs may play the same stored bytes.
    /// </summary>
    private async Task DeleteOldSourceFileAsync(string sourcePath, int songId, CancellationToken ct)
    {
        if (!ManagedSourceFiles.Contains(sourcePath, enricherOptions.CurrentValue, slskdOptions.CurrentValue))
        {
            logger.LogInformation(
                "Old source file left in place (read-only source library): {Path} — it will re-index as a new row",
                LogSanitizer.ForLog(sourcePath));
            return;
        }

        await DeleteUnlessSharedAsync(sourcePath, songId, "replaced source file", ct);
    }

    /// <summary>
    /// Deletes a managed file, unless it is an asset another live song still plays: that file stays,
    /// and its asset with it. An asset only this song used is marked purged as the file goes.
    /// </summary>
    private async Task DeleteUnlessSharedAsync(string path, int songId, string what, CancellationToken ct)
    {
        using var claim = await Assets.AudioAssetRegistry.ClaimAsync(ct);
        if (!await assetRegistry.TryPurgeForSongAsync(db, path, songId, ct))
        {
            logger.LogInformation("Left {What} in place: another song plays the same stored file {Path}", what, LogSanitizer.ForLog(path));
            return;
        }
        await db.SaveChangesAsync(ct);

        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Failed to delete {What} {Path}", what, LogSanitizer.ForLog(path));
        }
    }
}
