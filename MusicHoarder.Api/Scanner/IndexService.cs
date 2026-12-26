using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Scanner;

public record IndexResult(
    int TotalFiles,
    int NewFiles,
    int ChangedFiles,
    int DeletedFiles,
    int SkippedFiles,
    int FailedFiles,
    TimeSpan Duration);

public interface IIndexService
{
    /// <summary>
    /// Indexes one scan root. <paramref name="reportProgress"/> false runs silently — used by the
    /// post-download fast ingest, which may run concurrently with a full scan job and must not
    /// clobber that scan's progress display (<see cref="ScanProgressTracker.Start"/> overwrites the
    /// current state unconditionally).
    /// </summary>
    /// <summary>
    /// Scans <paramref name="directoryPath"/> and reconciles discovered files against the database.
    /// Clears the scoped <see cref="MusicHoarderDbContext"/> change tracker between batches so
    /// large scans stay bounded in memory and <c>DetectChanges</c> work; callers should not hold
    /// tracked entities on the same context across an index call.
    /// </summary>
    Task<IndexResult> IndexAsync(
        Guid scanId,
        string directoryPath,
        bool reportProgress = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes songs of files that just arrived, without looking at the rest of their folder. Leaves a file
    /// that already is the library owner's song to <see cref="IndexAsync"/>, as it does every other change
    /// on disk. Returns how many files it read.
    /// </summary>
    Task<int> IndexNewFilesAsync(IReadOnlyCollection<string> filePaths, CancellationToken cancellationToken);
}

public class IndexService(
    IFileScanner fileScanner,
    MusicHoarderDbContext dbContext,
    ScanProgressTracker progressTracker,
    IOwnerLookupService ownerLookup,
    ICoverArtResolver coverArtResolver,
    IOptionsMonitor<MusicEnricherOptions> options,
    MusicVideoChannel musicVideoChannel,
    ILogger<IndexService> logger) : IIndexService
{
    // Internal so other indexing-adjacent paths (e.g. the demo media seeder) share the same set.
    internal static readonly HashSet<string> SupportedExtensions =
    [
        ".mp3", ".flac", ".wav", ".m4a", ".ogg", ".wma", ".aac", ".opus", ".aiff"
    ];

    public async Task<IndexResult> IndexAsync(
        Guid scanId,
        string directoryPath,
        bool reportProgress = true,
        CancellationToken cancellationToken = default)
    {
        var startTime = DateTime.UtcNow;
        var opts = options.CurrentValue;

        logger.LogInformation("Starting index {ScanId} of {Directory}", scanId, directoryPath);

        var ownerId = ownerLookup.OwnerUserId;

        // A scan can cover more than one source root (the read-only music library + the writable
        // wishlist download staging dir). Scope change-detection AND deletion reconciliation to the
        // root being scanned, by its path prefix, so scanning one root never soft-deletes songs that
        // live under another (or wipes the library when a root is temporarily unscanned).
        if (!Directory.Exists(directoryPath))
        {
            logger.LogInformation("Index {ScanId} skipped — directory {Directory} does not exist", scanId, directoryPath);
            return new IndexResult(0, 0, 0, 0, 0, 0, DateTime.UtcNow - startTime);
        }

        var rootPrefix = NormalizeRootPrefix(directoryPath);

        // ── Phase 1: Load DB state for change detection ──────────────────────
        //
        // Background-service queries bypass the per-user query filter via
        // IgnoreQueryFilters() and explicitly scope to the owner. Demo rows (IsSynthetic)
        // are excluded — they don't exist on disk, so they can't be reconciled. Rows whose staged
        // source was released on purpose (SourceReleasedAtUtc) are excluded too: their file is
        // expected to be gone, and treating that as a deletion would hide a perfectly good library track.
        var existingSongs = await dbContext.Songs
            .IgnoreQueryFilters()
            .Where(s => s.OwnerUserId == ownerId && !s.IsSynthetic && !s.DeletedAtUtc.HasValue
                && !s.SourceReleasedAtUtc.HasValue)
            .Where(s => s.SourcePath.StartsWith(rootPrefix))
            .Select(s => new
            {
                s.SourcePath,
                s.LastModifiedUtc,
                s.FileSizeBytes,
                AssetSha256 = s.AudioAsset == null ? null : s.AudioAsset.Sha256,
            })
            .ToDictionaryAsync(s => s.SourcePath, cancellationToken);

        // Files that are another account's song (or committed download awaiting its song row) and not the
        // library owner's. Left out of the work here so a scan does not read and report them as new every
        // time; the decision that counts is made again in FlushBatchAsync, where a row saved since is visible.
        var heldForOthers = (await HeldPathsForOthers(ownerId)
                .Where(p => p.StartsWith(rootPrefix))
                .Distinct()
                .ToListAsync(cancellationToken))
            .Select(p => p.Replace('\\', '/'))
            .ToHashSet(StringComparer.Ordinal);

        // ── Phase 2: Discover files and classify ─────────────────────────────
        var allDiscoveredPaths = new HashSet<string>(StringComparer.Ordinal);
        var newFilePaths = new HashSet<string>(StringComparer.Ordinal);
        // New files left for a later scan because they are still being written. They can explain a drop
        // in the root's count (a folder copied to a new path), but they cannot vouch for it: a copy into
        // a readable folder must not hide songs that became unreadable elsewhere. See the guard below.
        var unsettledNewPaths = new HashSet<string>(StringComparer.Ordinal);
        var filesToProcess = new List<string>();

        // Files whose mtime moved while their bytes did not. Re-indexing one would reset its enrichment
        // and build for nothing, so only its stored mtime is moved (ApplyRestampsAsync).
        var restamps = new ConcurrentQueue<Restamp>();
        // Same-size files with a moved mtime whose indexed bytes are known by their asset's hash: hashed
        // before they are re-indexed, and restamped instead when the hash still matches.
        var hashChecks = new Dictionary<string, (string Sha256, Restamp Restamp)>(StringComparer.Ordinal);

        logger.LogInformation("Enumerating {Directory}…", directoryPath);

        // Files still being written are left for a later scan. Without this an automatic scan that
        // lands mid-copy indexes a truncated file: TagLib reads garbage (or nothing), and the row
        // burns an enrichment attempt — complete with its provider cooldown — before the next scan
        // notices the size/mtime moved and re-processes it. 0 disables the guard.
        //
        // Scoped to the user's source library, the only root written to by something we don't control.
        // The download-staging and sync-receive roots are app-managed and are scanned the instant a
        // file lands, carrying a one-shot force-cascade flag — deferring those would consume the flag
        // and strand a just-acquired track outside the library.
        var isSourceRoot = string.Equals(
            rootPrefix,
            NormalizeRootPrefix(opts.SourceDirectory ?? string.Empty),
            StringComparison.Ordinal);
        var settleCutoffUtc = opts.ScanSettleSeconds > 0 && isSourceRoot
            ? DateTime.UtcNow.AddSeconds(-opts.ScanSettleSeconds)
            : (DateTime?)null;
        var unsettledCount = 0;

        // The music-video directory defaults to <DownloadDirectory>/videos — inside this root. It holds
        // clips and their thumbnails, never library audio, but relying on .mp4 not being an indexed
        // extension is not enough: a clip fetch that dies between downloading its streams and merging
        // them leaves the audio stream (<stem>.f140.m4a) behind, and indexing it adds a nameless song.
        // Not counted as discovered either, so a row indexed from there by an older build is
        // soft-deleted.
        var videoDirectoryPrefix = NestedVideoDirectoryPrefix(rootPrefix, opts);

        foreach (var file in Directory.EnumerateFiles(directoryPath, "*.*", new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = true
        }))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!IsIndexable(file, rootPrefix, videoDirectoryPrefix))
                continue;

            // Counted as discovered even when unsettled: this set drives deletion reconciliation, so
            // omitting a file that is merely being rewritten would soft-delete its existing row.
            allDiscoveredPaths.Add(file);

            var fileInfo = new FileInfo(file);

            if (settleCutoffUtc is { } cutoff && fileInfo.LastWriteTimeUtc > cutoff)
            {
                unsettledCount++;
                if (!existingSongs.ContainsKey(file) && !heldForOthers.Contains(file.Replace('\\', '/')))
                    unsettledNewPaths.Add(file);
                continue;
            }

            if (!existingSongs.TryGetValue(file, out var existing))
            {
                if (heldForOthers.Contains(file.Replace('\\', '/')))
                    continue;
                filesToProcess.Add(file);
                newFilePaths.Add(file);
            }
            else if (existing.FileSizeBytes != fileInfo.Length)
            {
                filesToProcess.Add(file);
            }
            else if (!DateTimeIsEqualMicroseconds(existing.LastModifiedUtc, fileInfo.LastWriteTimeUtc))
            {
                // A recorded hash answers the question outright; only without one does a whole-second
                // mtime count as precision loss.
                var restamp = new Restamp(file, existing.LastModifiedUtc, fileInfo.LastWriteTimeUtc);
                if (existing.AssetSha256 is { } sha256)
                {
                    filesToProcess.Add(file);
                    hashChecks[file] = (sha256, restamp);
                }
                else if (LostSubSecondPrecision(existing.LastModifiedUtc, fileInfo.LastWriteTimeUtc))
                {
                    restamps.Enqueue(restamp);
                }
                else
                {
                    filesToProcess.Add(file);
                }
            }
        }

        // A song left these files for a better copy of the same recording. They stay on disk for whoever else
        // plays them, and a song that already has one keeps it; only a new song is not made from them.
        if (newFilePaths.Count + unsettledNewPaths.Count > 0)
        {
            var left = await LeftPathsAsync(cancellationToken);
            if (left.Count > 0)
            {
                bool IsLeft(string file) => left.TryGetValue(file.Replace('\\', '/'), out var size)
                    && new FileInfo(file) is var info && (!info.Exists || info.Length == size);
                filesToProcess.RemoveAll(file => newFilePaths.Contains(file) && IsLeft(file));
                newFilePaths.RemoveWhere(IsLeft);
                unsettledNewPaths.RemoveWhere(IsLeft);
            }
        }

        // In hosted storage a content-store file becomes a song only once its asset is saved, which
        // happens in the save that records whose download it is. A file without one is a download that
        // died between moving into the store and that save; indexing it would hand it to the library
        // owner whoever asked for it. A later download of the same bytes records it. A purged asset does
        // not count: a download of its bytes revives it in that same save.
        if (ContentStorePrefix(rootPrefix, opts) is { } storePrefix)
        {
            var stored = newFilePaths.Concat(unsettledNewPaths)
                .Select(file => (File: file, StoragePath: file.Replace('\\', '/')))
                .Where(f => f.StoragePath.StartsWith(storePrefix, StringComparison.Ordinal))
                .ToList();
            if (stored.Count > 0)
            {
                var storagePaths = stored.Select(f => f.StoragePath).ToList();
                var recorded = (await dbContext.AudioAssets
                        .Where(a => storagePaths.Contains(a.StoragePath) && a.PurgedAtUtc == null)
                        .Select(a => a.StoragePath)
                        .ToListAsync(cancellationToken))
                    .ToHashSet(StringComparer.Ordinal);
                var unrecorded = stored.Where(f => !recorded.Contains(f.StoragePath)).Select(f => f.File).ToHashSet(StringComparer.Ordinal);
                newFilePaths.ExceptWith(unrecorded);
                unsettledNewPaths.ExceptWith(unrecorded);
                filesToProcess.RemoveAll(unrecorded.Contains);
            }
        }

        var totalDiscovered = allDiscoveredPaths.Count;
        var newCount = newFilePaths.Count;
        var changedCount = filesToProcess.Count - newCount;
        var skippedCount = totalDiscovered - filesToProcess.Count;

        if (unsettledCount > 0)
            logger.LogInformation(
                "Deferred {Count} file(s) still being written (settled after {SettleSeconds}s) — a later scan picks them up",
                unsettledCount, opts.ScanSettleSeconds);

        logger.LogInformation(
            "Discovery complete: {Total} total, {New} new, {Changed} changed ({Hashing} of them hashed first to tell a touch from a change), {Skipped} unchanged",
            totalDiscovered, newCount, changedCount, hashChecks.Count, skippedCount);

        // A root holding far fewer files than it has songs is more likely unmounted (an empty mountpoint
        // still exists) or partly unreadable than emptied on purpose, so this scan leaves it alone, as it
        // would an offline root. Indexing the files it did find would be wrong too: a file moved while
        // its old path was unreadable would gain a second row, and those extra rows would keep the root
        // over the limit after it heals. Rows the scan skips by rule (see IsIndexable) are never found,
        // so they do not count as songs the root should hold. Only files that are, or are about to
        // become, the owner's songs count as found: another account's files, or unrecorded content-store
        // files, sitting in a readable part of the root must not hide the loss of the owner's songs.
        // Files still being written only postpone the decision until they settle (see unsettledNewPaths).
        var knownSongs = existingSongs.Keys.Count(path => IsIndexable(path, rootPrefix, videoDirectoryPrefix));
        var songsFound = allDiscoveredPaths.Count(existingSongs.ContainsKey) + newCount;
        if (RootShrankTooFar(knownSongs, songsFound, opts.ScanMaxDeletionPercent))
        {
            if (RootShrankTooFar(knownSongs, songsFound + unsettledNewPaths.Count, opts.ScanMaxDeletionPercent))
                logger.LogWarning(
                    "Index {ScanId} left {Directory} unchanged: it holds {Found} of the owner's file(s) but {Known} song(s) are known there. " +
                    "A drop of more than {Percent}% looks like an unmounted or unreadable share, not deleted files. " +
                    "If the files really are gone, set MusicEnricher:ScanMaxDeletionPercent to 0 and restart, let one scan run, then restore it and restart again.",
                    scanId, directoryPath, songsFound, knownSongs, opts.ScanMaxDeletionPercent);
            else
                logger.LogInformation(
                    "Index {ScanId} left {Directory} unchanged until {Unsettled} new file(s) still being written settle: " +
                    "it holds {Found} other file(s) of the owner's but {Known} song(s) are known there",
                    scanId, directoryPath, unsettledNewPaths.Count, songsFound, knownSongs);
            if (reportProgress)
            {
                progressTracker.Start(scanId, totalDiscovered);
                progressTracker.AddSkipped(totalDiscovered);
                progressTracker.Complete(scanId);
            }
            return new IndexResult(totalDiscovered, 0, 0, 0, 0, 0, DateTime.UtcNow - startTime);
        }

        // ── Phase 3: Soft-delete files no longer on disk ──────────────────────
        var deletedCount = await MarkDeletedAsync(existingSongs.Keys, allDiscoveredPaths, cancellationToken);
        await ApplyRestampsAsync(restamps, cancellationToken);

        if (reportProgress)
        {
            progressTracker.Start(scanId, totalDiscovered);
            progressTracker.AddSkipped(skippedCount);
        }

        if (filesToProcess.Count == 0)
        {
            if (reportProgress) progressTracker.Complete(scanId);
            return new IndexResult(totalDiscovered, newCount, changedCount, deletedCount, skippedCount, 0,
                DateTime.UtcNow - startTime);
        }

        // ── Phase 4: Channel pipeline ─────────────────────────────────────────
        //   Stage A: feed file paths into a bounded channel
        //   Stage B: process (tags + fpcalc) concurrently, bounded by SemaphoreSlim
        //   Stage C: batch-write processed records to DB (single consumer)

        var processedChannel = Channel.CreateBounded<SongMetadata>(new BoundedChannelOptions(opts.DbBatchSize * 2)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });

        var semaphore = new SemaphoreSlim(opts.SmbConcurrency, opts.SmbConcurrency);
        var failedCount = 0;
        var sameBytesCount = 0;

        // Folder-level cover art (cover/folder/front.*) is a property of the directory, so resolve
        // it once per directory and reuse across every track in that folder — the scan is parallel.
        var folderCoverCache = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);

        // The writer is the channel's only reader. If it fails, the producers must stop too, or they
        // fill the bounded channel and wait on it forever, leaving the scan job Running.
        using var producersCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var processingTask = Task.Run(async () =>
        {
            try
            {
                await Parallel.ForEachAsync(
                    filesToProcess,
                    new ParallelOptions
                    {
                        // Match the SMB concurrency (the semaphore that actually gates IO) rather
                        // than 2×: the extra in-flight tasks only blocked more thread-pool threads
                        // on synchronous TagLib reads, starving request handling under load.
                        MaxDegreeOfParallelism = opts.SmbConcurrency,
                        CancellationToken = producersCts.Token
                    },
                    async (filePath, ct) =>
                    {
                        await semaphore.WaitAsync(ct);
                        try
                        {
                            if (hashChecks.TryGetValue(filePath, out var check)
                                && await StillHasBytesAsync(filePath, check.Sha256, ct))
                            {
                                restamps.Enqueue(check.Restamp);
                                Interlocked.Increment(ref sameBytesCount);
                                if (reportProgress) progressTracker.IncrementSkipped();
                                return;
                            }

                            var metadata = await ReadSongAsync(
                                filePath, ownerId,
                                directory => folderCoverCache.GetOrAdd(directory, d => coverArtResolver.DirectoryHasCoverImage(d)), ct);

                            if (metadata is not null)
                            {
                                await processedChannel.Writer.WriteAsync(metadata, ct);

                                if (reportProgress)
                                {
                                    if (newFilePaths.Contains(filePath))
                                        progressTracker.IncrementNew();
                                    else
                                        progressTracker.IncrementChanged();
                                }
                            }
                            else
                            {
                                Interlocked.Increment(ref failedCount);
                                if (reportProgress) progressTracker.IncrementFailed();
                                logger.LogWarning("Skipping {File}: scanner returned null", Path.GetFileName(filePath));
                            }

                            if (reportProgress)
                            {
                                var processed = progressTracker.GetCurrent()?.Processed ?? 0;
                                if (processed % 100 == 0)
                                {
                                    logger.LogInformation(
                                        "Progress {ScanId}: {Processed}/{Total} processed",
                                        scanId, processed, filesToProcess.Count);
                                }
                            }
                        }
                        finally
                        {
                            semaphore.Release();
                        }
                    });
            }
            finally
            {
                processedChannel.Writer.Complete();
            }
        }, producersCts.Token);

        try
        {
            try
            {
                await WriteToDbAsync(processedChannel.Reader, opts.DbBatchSize, startTime, cancellationToken);
            }
            catch
            {
                // Report the writer's error, not the cancellation it causes in the producers.
                await producersCts.CancelAsync();
                await processingTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw;
            }

            await processingTask;
            await ApplyRestampsAsync(restamps, cancellationToken);
            changedCount -= sameBytesCount;
            skippedCount += sameBytesCount;
        }
        finally
        {
            // Also when the scan failed or was cancelled: the dashboard reads an incomplete
            // tracker as a scan still running.
            if (reportProgress) progressTracker.Complete(scanId);
        }

        var duration = DateTime.UtcNow - startTime;
        logger.LogInformation(
            "Index {ScanId} complete: Total={Total}, New={New}, Changed={Changed}, Deleted={Deleted}, Skipped={Skipped}, Failed={Failed}, Duration={Duration:F1}s",
            scanId, totalDiscovered, newCount, changedCount, deletedCount, skippedCount, failedCount, duration.TotalSeconds);

        return new IndexResult(totalDiscovered, newCount, changedCount, deletedCount, skippedCount, failedCount, duration);
    }

    public async Task<int> IndexNewFilesAsync(IReadOnlyCollection<string> filePaths, CancellationToken cancellationToken)
    {
        if (filePaths.Count == 0)
            return 0;

        var startTime = DateTime.UtcNow;
        var ownerId = ownerLookup.OwnerUserId;
        var known = await dbContext.Songs
            .IgnoreQueryFilters()
            .Where(s => s.OwnerUserId == ownerId && s.DeletedAtUtc == null && filePaths.Contains(s.SourcePath))
            .Select(s => s.SourcePath)
            .ToListAsync(cancellationToken);

        var read = new List<SongMetadata>();
        foreach (var filePath in filePaths.Except(known, StringComparer.Ordinal))
        {
            if (!SupportedExtensions.Contains(Path.GetExtension(filePath).ToLowerInvariant()))
                continue;
            if (await ReadSongAsync(filePath, ownerId, coverArtResolver.DirectoryHasCoverImage, cancellationToken) is { } metadata)
                read.Add(metadata);
        }

        if (read.Count > 0)
            await FlushBatchAsync(read, startTime, cancellationToken);
        return read.Count;
    }

    // ── Private helpers ───────────────────────────────────────────────────────

    private async Task<SongMetadata?> ReadSongAsync(
        string filePath, Guid ownerId, Func<string, bool> directoryHasCover, CancellationToken ct)
    {
        var metadata = await fileScanner.ScanFileAsync(filePath, tagsOnly: true, ct);
        if (metadata is null)
            return null;

        metadata.OwnerUserId = ownerId;

        // HasCoverArt already reflects embedded art (set by the scanner); OR in a
        // sibling cover/folder/front.* image so the grid shows art whether it's in
        // the file or in the directory (Navidrome's resolution order).
        if (!metadata.HasCoverArt && Path.GetDirectoryName(filePath) is { Length: > 0 } directory)
            metadata.HasCoverArt = directoryHasCover(directory);
        return metadata;
    }

    /// <summary>
    /// Links rows this batch creates or revives to the downloaded wishlist items that claim their files,
    /// in the caller's save: the row is saved with its origin and intent, so no reader sees a track
    /// fetched for a collection without them. A download reaches a scanned folder only after its item is
    /// saved (<see cref="DownloadPublication"/>), so the claim is always there to find. Returns the
    /// songs whose downloaded video was promoted, to be aligned once saved.
    /// </summary>
    private async Task<List<SongMetadata>> LinkClaimedDownloadsAsync(
        List<SongMetadata> created, List<SongMetadata> revived, CancellationToken ct)
    {
        var promoted = new List<SongMetadata>();
        var downloadRoot = string.IsNullOrWhiteSpace(options.CurrentValue.DownloadDirectory)
            ? null
            : NormalizeRootPrefix(options.CurrentValue.DownloadDirectory);
        var rows = created.Concat(revived)
            .Where(s => SongOriginResolver.IsUnder(s.SourcePath, downloadRoot))
            .ToList();
        if (rows.Count == 0) return promoted;

        var ownerId = ownerLookup.OwnerUserId;
        var paths = rows.Select(s => s.SourcePath).ToList();
        var claims = await dbContext.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.OwnerUserId == ownerId
                && w.Status == WishlistItemStatus.Downloaded
                && paths.Contains(w.DownloadedFilePath!)
                // An item linked to a live song keeps it; a revived row is still deleted here.
                && (w.DownloadedSongId == null || w.DownloadedSong!.DeletedAtUtc != null))
            .ToListAsync(ct);
        if (claims.Count == 0) return promoted;

        // A revived row may keep links from before it was deleted; they count toward its intent.
        var revivedIds = revived.Select(s => s.Id).ToList();
        var earlierLinks = revivedIds.Count == 0
            ? []
            : await dbContext.WishlistItems
                .IgnoreQueryFilters()
                .Where(w => w.OwnerUserId == ownerId
                    && w.DownloadedSongId != null
                    && revivedIds.Contains(w.DownloadedSongId.Value))
                .ToListAsync(ct);
        var videos = revivedIds.Count == 0
            ? []
            : await dbContext.SongMusicVideos
                .IgnoreQueryFilters()
                .Where(v => revivedIds.Contains(v.SongId))
                .ToDictionaryAsync(v => v.SongId, ct);

        var now = DateTime.UtcNow;
        var songByPath = rows.ToDictionary(s => s.SourcePath, StringComparer.Ordinal);
        foreach (var claim in claims.GroupBy(w => w.DownloadedFilePath!))
        {
            var song = songByPath[claim.Key];
            var isRevived = revived.Contains(song);
            var links = claim.Concat(earlierLinks.Where(w => isRevived && w.DownloadedSongId == song.Id)).Distinct();
            song.AcquisitionIntent = WishlistItemOrigins.IntentOf(links.Select(w => w.Origin));
            foreach (var item in claim)
            {
                item.DownloadedSong = song;
                item.UpdatedAtUtc = now;
            }

            var existingVideo = isRevived ? videos.GetValueOrDefault(song.Id) : null;
            if (existingVideo is { PurgedAtUtc: null }) continue;
            var withVideo = claim.FirstOrDefault(w =>
                w.DownloadedVideoFilePath is { } video && File.Exists(video));
            if (withVideo is null) continue;
            var row = WishlistDownloadProcessor.DownloadedVideoRow(withVideo, now);
            if (existingVideo is null)
            {
                row.Song = song;
                dbContext.SongMusicVideos.Add(row);
            }
            else
            {
                existingVideo.Replace(row);
            }
            promoted.Add(song);
        }

        return promoted;
    }

    /// <summary>
    /// The smallest drop in a root's file count that can trip <see cref="MusicEnricherOptions.ScanMaxDeletionPercent"/>.
    /// Below this a small root (a handful of staged downloads) reconciles normally even when it empties.
    /// </summary>
    internal const int DeletionGuardMinimumFiles = 20;

    /// <summary>
    /// Whether a file under the root is one the scan indexes. A row whose path fails this is never
    /// counted as discovered, so reconciliation soft-deletes it.
    /// </summary>
    private static bool IsIndexable(string file, string rootPrefix, string? videoDirectoryPrefix)
    {
        if (!SupportedExtensions.Contains(Path.GetExtension(file).ToLowerInvariant()))
            return false;

        // Skip dot-files and anything under a dot-directory within the root: in-flight sync
        // uploads (.incoming/), Syncthing's .stfolder, .Trash, macOS ._ resource forks — none
        // are library content, and a half-written upload indexed mid-stream would create a
        // corrupt-file row that immediately re-scans as changed.
        if (HasHiddenSegment(file, rootPrefix))
            return false;

        return videoDirectoryPrefix is null
            || !file.Replace('\\', '/').StartsWith(videoDirectoryPrefix, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether the root holds so many fewer files than it has known songs that the missing ones are more
    /// likely unreachable than deleted. Compares counts rather than paths, so a reorganised folder,
    /// whose files are found again under new paths, still reconciles.
    /// </summary>
    internal static bool RootShrankTooFar(int knownSongs, int filesFound, int maxDeletionPercent)
    {
        var shrinkage = knownSongs - filesFound;
        return maxDeletionPercent > 0
            && shrinkage >= DeletionGuardMinimumFiles
            && shrinkage * 100L > knownSongs * (long)maxDeletionPercent;
    }

    private async Task<int> MarkDeletedAsync(
        IEnumerable<string> existingPaths,
        HashSet<string> discoveredPaths,
        CancellationToken ct)
    {
        var deletedPaths = existingPaths.Where(p => !discoveredPaths.Contains(p)).ToList();
        if (deletedPaths.Count == 0) return 0;

        // Re-checked here, not only in the phase-1 snapshot: a staged-source release that marks a row
        // *after* that snapshot was taken but *before* discovery reached its file would otherwise be
        // read as a deletion. The marker is written before the file is unlinked, so this query sees it.
        var ownerId = ownerLookup.OwnerUserId;
        var deletedSongs = await dbContext.Songs
            .IgnoreQueryFilters()
            .Where(s => s.OwnerUserId == ownerId && !s.IsSynthetic && !s.SourceReleasedAtUtc.HasValue
                && deletedPaths.Contains(s.SourcePath))
            .ToListAsync(ct);

        foreach (var song in deletedSongs)
            song.SoftDelete();

        await dbContext.SaveChangesAsync(ct);
        // The scan's context outlives this pass; drop soft-deleted rows before Phase 4 writes batches.
        dbContext.ChangeTracker.Clear();
        logger.LogInformation("Marked {Count} files as deleted", deletedSongs.Count);
        return deletedSongs.Count;
    }

    private async Task WriteToDbAsync(
        ChannelReader<SongMetadata> reader,
        int batchSize,
        DateTime scanStartedUtc,
        CancellationToken ct)
    {
        var batch = new List<SongMetadata>(batchSize);

        await foreach (var metadata in reader.ReadAllAsync(ct))
        {
            batch.Add(metadata);
            if (batch.Count >= batchSize)
            {
                await FlushBatchAsync(batch, scanStartedUtc, ct);
                batch.Clear();
            }
        }

        if (batch.Count > 0)
            await FlushBatchAsync(batch, scanStartedUtc, ct);
    }

    private async Task FlushBatchAsync(List<SongMetadata> batch, DateTime scanStartedUtc, CancellationToken ct)
    {
        // Re-indexing a changed file clears its asset link; under the claim, so adoption or a hosted
        // build cannot save a link to the old bytes after this batch has cleared it.
        using var assetClaim = await Assets.AudioAssetRegistry.ClaimAsync(ct);
        var ownerId = ownerLookup.OwnerUserId;
        var paths = new HashSet<string>(batch.Select(m => m.SourcePath), StringComparer.Ordinal);

        // ProviderAttempts is included because the changed-file branch below calls ResetEnrichment,
        // which clears that collection — on an unloaded navigation the Clear() is a silent no-op and
        // the stale attempts survive, so the providers never re-run against the new file content.
        var existingByPath = await dbContext.Songs
            .IgnoreQueryFilters()
            .Include(s => s.ProviderAttempts)
            .Where(s => s.OwnerUserId == ownerId && !s.IsSynthetic && paths.Contains(s.SourcePath))
            .ToDictionaryAsync(s => s.SourcePath, ct);

        // Decided here, under the claim: a download for another account stores its file, commits its
        // claim, and writes that account's row under the same claim, so a file found at any point is
        // seen as theirs. Query both native and forward-slash forms so Windows scans match stored paths.
        var lookupPaths = new HashSet<string>(
            batch.SelectMany(m => new[] { m.SourcePath, m.SourcePath.Replace('\\', '/') }),
            StringComparer.Ordinal);
        var heldForOthers = (await HeldPathsForOthers(ownerId)
                .Where(p => lookupPaths.Contains(p))
                .Distinct()
                .ToListAsync(ct))
            .Select(p => p.Replace('\\', '/'))
            .ToHashSet(StringComparer.Ordinal);

        // Also decided here: a song may have left its file for a better one after this scan listed it.
        var left = await LeftPathsAsync(ct);

        // And here: a file read before this claim may have been deleted since (UnusedFiles). A purge from
        // before this scan does not count, or a file put back at its old path would never be a song again.
        var purged = (await dbContext.AudioAssets
                .Where(a => a.PurgedAtUtc >= scanStartedUtc && lookupPaths.Contains(a.StoragePath))
                .Select(a => a.StoragePath)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);

        var created = new List<SongMetadata>();
        var revived = new List<SongMetadata>();
        foreach (var metadata in batch)
        {
            if (heldForOthers.Contains(metadata.SourcePath.Replace('\\', '/')))
                continue;

            var existing = existingByPath.GetValueOrDefault(metadata.SourcePath);
            if (existing is not { DeletedAtUtc: null } && left.TryGetValue(metadata.SourcePath.Replace('\\', '/'), out var size) && size == metadata.FileSizeBytes)
                continue;
            if (existing is not { DeletedAtUtc: null }
                && (purged.Contains(metadata.SourcePath.Replace('\\', '/'))
                    || Assets.AudioAssetRegistry.IsDeleteReserved(metadata.SourcePath)
                    || !File.Exists(metadata.SourcePath)))
                continue;

            // Another index saved this very file since this one listed it: a scan and the index of a running
            // import overlap. Doing it again would undo the song's enrichment and build.
            if (existing is { DeletedAtUtc: null, SourceReleasedAtUtc: null } && existing.FileSizeBytes == metadata.FileSizeBytes
                && DateTimeIsEqualMicroseconds(existing.LastModifiedUtc, metadata.LastModifiedUtc))
                continue;

            if (existing is not null)
            {
                if (existing.DeletedAtUtc is not null)
                    revived.Add(existing);
                // The captured originals are the old file's tags. Dropped, so the next match captures the new ones.
                existing.RestoreOriginalMetadata();
                existing.OriginalMetadataCaptured = false;
                existing.FileSizeBytes = metadata.FileSizeBytes;
                existing.LastModifiedUtc = metadata.LastModifiedUtc;
                existing.Artist = metadata.Artist;
                existing.AlbumArtist = metadata.AlbumArtist;
                existing.Album = metadata.Album;
                existing.Title = metadata.Title;
                existing.Year = metadata.Year;
                existing.TrackNumber = metadata.TrackNumber;
                existing.DurationSeconds = metadata.DurationSeconds;
                existing.DurationMs = metadata.DurationMs;
                existing.Fingerprint = metadata.Fingerprint;
                existing.Bitrate = metadata.Bitrate;
                existing.ReplayGainTrackGain = metadata.ReplayGainTrackGain;
                existing.ReplayGainTrackPeak = metadata.ReplayGainTrackPeak;
                existing.ReplayGainAlbumGain = metadata.ReplayGainAlbumGain;
                existing.ReplayGainAlbumPeak = metadata.ReplayGainAlbumPeak;
                existing.HasCoverArt = metadata.HasCoverArt;
                existing.IndexedAtUtc = metadata.IndexedAtUtc;
                // Deliberately NOT overwritten: re-indexing a file whose bytes changed is the same track
                // being refreshed, not a new acquisition. `??=` only fills rows predating the column.
                existing.AcquiredAtUtc ??= metadata.AcquiredAtUtc;
                existing.DeletedAtUtc = null;
                // A file is back at a path whose staged copy had been released: it is a source again.
                existing.ClearSourceRelease();
                // The bytes the asset was hashed from may be gone; the next hosted build or adoption
                // pass links the file as it is now. Written even when it reads null here, so a link
                // adoption saved since this row was loaded is cleared too.
                existing.AudioAssetId = null;
                dbContext.Entry(existing).Property(s => s.AudioAssetId).IsModified = true;

                // File content changed — clear stale downstream state so fingerprint
                // and enrichment re-run for this track.
                existing.ResetEnrichment(restoreOriginal: false);
                existing.ResetLibraryBuild();
                existing.ClearFingerprintFailure();
            }
            else
            {
                dbContext.Songs.Add(metadata);
                created.Add(metadata);
            }
        }

        var promotedVideos = await LinkClaimedDownloadsAsync(created, revived, ct);
        await dbContext.SaveChangesAsync(ct);

        // Every promoted video visits the worker, as when the download linker promotes one.
        foreach (var song in promotedVideos)
            musicVideoChannel.Enqueue(new MusicVideoWorkItem(song.Id, MusicVideoWorkKind.Align));

        // The scan runs on one context across all batches; clearing it here keeps DetectChanges and
        // memory O(batch) instead of growing with the whole library.
        dbContext.ChangeTracker.Clear();
    }

    /// <summary>
    /// Files on disk that no new song is made from (<see cref="AudioAsset.LeftPaths"/>). Few assets have any. With
    /// their size, so that another file put in the same place does become a song.
    /// </summary>
    private async Task<Dictionary<string, long>> LeftPathsAsync(CancellationToken ct) =>
        (await dbContext.AudioAssets.Where(a => a.LeftPaths != null).Select(a => new { a.LeftPaths, a.SizeBytes }).ToListAsync(ct))
            .SelectMany(a => a.LeftPaths!.Select(path => (path, a.SizeBytes)))
            .DistinctBy(left => left.path)
            .ToDictionary(left => left.path, left => left.SizeBytes, StringComparer.Ordinal);

    /// <summary>
    /// Paths of other accounts whose file the scan must not turn into a library owner's song: either a
    /// song row of another account (including soft-deleted rows, so a removed song never comes back as
    /// the library owner's) or a committed non-owner download whose song row has not been written yet.
    /// The file is the library owner's too when they have a live row there, or while a download or
    /// quality upgrade of their own waits for the scan to ingest it (the same bytes, fetched again for
    /// them). Once that download is linked, or that upgrade has ended, it no longer claims the file.
    /// A download whose link the worker cleared after its song was soft-deleted claims the file again on
    /// purpose: a soft delete the scan does not honor (a bare delete, a file missed by one scan) is undone
    /// as it is when nobody else holds the file. A removal meant to stick clears the request's path.
    /// </summary>
    private IQueryable<string> HeldPathsForOthers(Guid ownerId)
    {
        var songPaths = dbContext.Songs
            .IgnoreQueryFilters()
            .ExcludingDemoTenant()
            .Where(s => s.OwnerUserId != ownerId)
            .Select(s => s.SourcePath);

        var pendingDownloadPaths = dbContext.WishlistItems
            .IgnoreQueryFilters()
            .ExcludingDemoTenant()
            .Where(w => w.OwnerUserId != ownerId
                && w.Status == WishlistItemStatus.Downloading
                && w.DownloadedFilePath != null)
            .Select(w => w.DownloadedFilePath!);

        return songPaths
            .Concat(pendingDownloadPaths)
            .Where(path => !dbContext.Songs.IgnoreQueryFilters().Any(o =>
                o.OwnerUserId == ownerId && o.DeletedAtUtc == null && o.SourcePath == path))
            .Where(path => !dbContext.WishlistItems.IgnoreQueryFilters().Any(w =>
                w.OwnerUserId == ownerId && w.DownloadedFilePath == path
                && w.Status == WishlistItemStatus.Downloaded && w.DownloadedSongId == null))
            .Where(path => !dbContext.UpgradeRequests.IgnoreQueryFilters().Any(u =>
                u.OwnerUserId == ownerId && u.DownloadedFilePath == path
                && u.Status == UpgradeRequestStatus.AwaitingIngest));
    }

    /// <summary>
    /// Normalizes a scan root to a forward-slash prefix ending in a separator, so a prefix match on
    /// <see cref="SongMetadata.SourcePath"/> selects only files beneath it (and not a sibling root that
    /// merely shares a name prefix, e.g. <c>/music</c> vs <c>/music-downloads</c>).
    /// </summary>
    internal static string NormalizeRootPrefix(string directoryPath)
        => directoryPath.Replace('\\', '/').TrimEnd('/') + "/";

    /// <summary>
    /// True when any path segment BELOW the scan root starts with a dot (hidden file or a file
    /// inside a hidden directory). Segments of the root itself don't count, so a root like
    /// <c>/srv/.media/music</c> still scans.
    /// </summary>
    internal static bool HasHiddenSegment(string filePath, string rootPrefix)
    {
        var normalized = filePath.Replace('\\', '/');
        if (!normalized.StartsWith(rootPrefix, StringComparison.Ordinal))
            return false;
        foreach (var segment in normalized[rootPrefix.Length..].Split('/'))
        {
            if (segment.StartsWith('.'))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The music-video directory's prefix when it sits strictly beneath <paramref name="rootPrefix"/>,
    /// else null. A video directory equal to the root is not skipped — that would skip the root.
    /// </summary>
    internal static string? NestedVideoDirectoryPrefix(string rootPrefix, MusicEnricherOptions opts)
    {
        var videoDirectory = MusicVideoDownloader.ResolveVideoDirectory(opts);
        if (string.IsNullOrWhiteSpace(videoDirectory))
            return null;
        var prefix = NormalizeRootPrefix(videoDirectory);
        return prefix.Length > rootPrefix.Length && prefix.StartsWith(rootPrefix, StringComparison.Ordinal)
            ? prefix
            : null;
    }

    /// <summary>
    /// The content store's prefix in hosted storage when it lies within <paramref name="rootPrefix"/>,
    /// else null.
    /// </summary>
    private static string? ContentStorePrefix(string rootPrefix, MusicEnricherOptions opts)
    {
        if (opts.StorageMode != StorageMode.Hosted || string.IsNullOrWhiteSpace(opts.ResolvedContentStoreDirectory))
            return null;
        var prefix = NormalizeRootPrefix(opts.ResolvedContentStoreDirectory);
        return prefix.StartsWith(rootPrefix, StringComparison.Ordinal) ? prefix : null;
    }

    internal static bool DateTimeIsEqualMicroseconds(DateTime a, DateTime b)
        => Math.Abs((a - b).TotalMicroseconds) < 1;

    /// <summary>
    /// True when <paramref name="fileUtc"/> is <paramref name="indexedUtc"/> cut or rounded to a whole
    /// second: the file was copied to storage that keeps whole-second modification times (SFTP, some
    /// network shares) and read back with the fraction gone. Storage coarser than a second (FAT and zip keep
    /// two) moves the mtime further and is not covered. Used only for rows with no recorded hash. A
    /// same-size replacement whose mtime lands on that same whole second goes unnoticed: the price of not
    /// re-enriching a whole library that moved.
    /// </summary>
    internal static bool LostSubSecondPrecision(DateTime indexedUtc, DateTime fileUtc)
        => fileUtc.Ticks % TimeSpan.TicksPerSecond == 0
           && Math.Abs((indexedUtc - fileUtc).Ticks) < TimeSpan.TicksPerSecond;

    /// <summary>A file whose bytes are the ones indexed at <paramref name="IndexedUtc"/>, now dated <paramref name="FileUtc"/>.</summary>
    private sealed record Restamp(string Path, DateTime IndexedUtc, DateTime FileUtc);

    /// <summary>Whether the file still hashes to <paramref name="sha256"/>. False when it cannot be read.</summary>
    private async Task<bool> StillHasBytesAsync(string path, string sha256, CancellationToken ct)
    {
        try
        {
            return (await Assets.AudioAssetRegistry.HashAsync(path, ct)).Sha256 == sha256;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not hash {File}; re-indexing it as changed", Path.GetFileName(path));
            return false;
        }
    }

    /// <summary>
    /// Moves the stored mtime of each restamped row to its file's, and nothing else: the match, the build
    /// and the asset link all describe bytes that did not change. Saving the mtime keeps the next scan from
    /// looking again, and keeps the jobs that compare it exactly (asset adoption, the fingerprint sweep's
    /// failure stamp) agreeing with the file. A row re-indexed since discovery read it is left alone.
    /// </summary>
    private async Task ApplyRestampsAsync(ConcurrentQueue<Restamp> restamps, CancellationToken ct)
    {
        var drained = new List<Restamp>();
        while (restamps.TryDequeue(out var restamp))
            drained.Add(restamp);

        var ownerId = ownerLookup.OwnerUserId;
        foreach (var chunk in drained.Chunk(options.CurrentValue.DbBatchSize))
        {
            var batch = chunk.ToDictionary(r => r.Path, StringComparer.Ordinal);
            var paths = batch.Keys.ToList();
            // Under the claim, as the other writers of a row's file facts (upgrade merges, downloads, the
            // hosted build and adoption) hold it, so none saves between this read and this save.
            using var claim = await Assets.AudioAssetRegistry.ClaimAsync(ct);
            var songs = await dbContext.Songs
                .IgnoreQueryFilters()
                .Where(s => s.OwnerUserId == ownerId && !s.IsSynthetic && s.DeletedAtUtc == null
                    && !s.SourceReleasedAtUtc.HasValue && paths.Contains(s.SourcePath))
                .ToListAsync(ct);
            foreach (var song in songs)
            {
                var restamp = batch[song.SourcePath];
                if (!DateTimeIsEqualMicroseconds(song.LastModifiedUtc, restamp.IndexedUtc))
                    continue;
                if (song.FingerprintFailedLastModifiedUtc == song.LastModifiedUtc)
                    song.FingerprintFailedLastModifiedUtc = restamp.FileUtc;
                song.LastModifiedUtc = restamp.FileUtc;
            }
            await dbContext.SaveChangesAsync(ct);
            // A library that moved restamps every row in it; the scan's context outlives this pass and
            // must not keep them all.
            foreach (var song in songs)
                dbContext.Entry(song).State = EntityState.Detached;
        }
    }
}
