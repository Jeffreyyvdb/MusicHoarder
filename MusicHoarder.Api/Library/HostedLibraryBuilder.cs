using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

/// <summary>
/// The library build in <see cref="StorageMode.Hosted"/>. A song is built by linking it to the
/// <see cref="AudioAsset"/> of the file it already has and marking it Done: nothing is copied, no tags
/// are written, and the destination tree is never touched. The tags the app shows live in the database.
/// It takes the same candidates as the folder build (<see cref="LibraryBuildQuery.BuildCandidates"/>
/// with <c>hostedStorage</c>), so the pending-work poll agrees with it.
/// </summary>
public sealed class HostedLibraryBuilder(
    IServiceScopeFactory scopeFactory,
    AudioAssetRegistry registry,
    IOptions<MusicEnricherOptions> options,
    Observability.PipelineMetrics metrics,
    ILogger<HostedLibraryBuilder> logger) : ILibraryBuilderService
{
    internal const string MissingFileError = "The audio file is missing.";
    internal const string UnreadableFileError = "The audio file could not be read.";
    internal const int CommitSubBatchSize = 20;

    public async Task<LibraryBuildBatchResult> ProcessNextBatchAsync(Guid runId, CancellationToken ct = default)
    {
        var startedAt = DateTime.UtcNow;
        var opts = options.Value;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var songs = await LibraryBuildQuery.BuildCandidates(
                db.Songs.IgnoreQueryFilters(),
                LibraryBuildQuery.LyricsWaitCutoff(opts),
                opts.MaxLibraryBuildAttempts,
                opts.EnableBuildNeedsReview,
                db.UpgradeRequests.IgnoreQueryFilters(),
                hostedStorage: true)
            .OrderBy(s => s.Id)
            .Take(opts.LibraryBuilderBatchSize)
            .ToListAsync(ct);
        if (songs.Count == 0)
            return new LibraryBuildBatchResult(0, 0, 0, DateTime.UtcNow - startedAt);

        // Hashing reads the whole file; do it in parallel, off the context.
        var read = new ConcurrentDictionary<int, AudioFileFacts?>();
        var unreadable = new ConcurrentDictionary<int, bool>();
        await Parallel.ForEachAsync(
            songs.Where(NeedsRead),
            new ParallelOptions { MaxDegreeOfParallelism = opts.LibraryBuilderWorkerConcurrency, CancellationToken = ct },
            async (song, token) =>
            {
                try
                {
                    read[song.Id] = await registry.ReadAsync(song.SourcePath, token);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "Hosted build could not read song {SongId}", song.Id);
                    unreadable[song.Id] = true;
                }
            });

        // Pre-query existing assets for all hashed and content-store candidates outside Claims so
        // any missing content-store asset read or in-place SHA-256 verification runs lock-free.
        var contentStoreShas = new Dictionary<int, string>();
        foreach (var song in songs)
        {
            if (song.AudioAssetId is null
                && !song.IsSourceReleased
                && !AudioAssetRegistry.IsRestampReserved(song.SourcePath)
                && registry.ContentStoreSha(song.SourcePath) is { } sha)
            {
                contentStoreShas[song.Id] = sha;
            }
        }

        var candidateShas = read.Values
            .Where(f => f is not null)
            .Select(f => f!.Sha256)
            .Concat(contentStoreShas.Values)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var existingSnapshot = candidateShas.Count > 0
            ? await db.AudioAssets
                .AsNoTracking()
                .Where(a => candidateShas.Contains(a.Sha256))
                .Select(a => new { a.Sha256, a.StoragePath, a.PurgedAtUtc })
                .ToListAsync(ct)
            : [];
        var existingShaSet = existingSnapshot.Select(a => a.Sha256).ToHashSet(StringComparer.Ordinal);

        // A content-store file without an AudioAsset row yet needs ReadAsync; do it outside Claims.
        var missingContentStoreSongs = songs
            .Where(s => contentStoreShas.TryGetValue(s.Id, out var sha)
                && !existingShaSet.Contains(sha)
                && File.Exists(s.SourcePath))
            .ToList();
        if (missingContentStoreSongs.Count > 0)
        {
            await Parallel.ForEachAsync(
                missingContentStoreSongs,
                new ParallelOptions { MaxDegreeOfParallelism = opts.LibraryBuilderWorkerConcurrency, CancellationToken = ct },
                async (song, token) =>
                {
                    try
                    {
                        read[song.Id] = await registry.ReadAsync(song.SourcePath, token);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning(ex, "Hosted build could not read song {SongId}", song.Id);
                        unreadable[song.Id] = true;
                    }
                });
        }

        // Verify in-place existing asset files outside Claims (using HashAsync, not TagLib ReadAsync).
        var verifiedStorage = await registry.VerifyStorageAsync(
            existingSnapshot
                .Where(a => a.PurgedAtUtc is null)
                .Select(a => (a.StoragePath, a.Sha256)),
            opts.LibraryBuilderWorkerConcurrency,
            ct);

        var done = 0;
        var failed = 0;
        foreach (var subBatch in songs.Chunk(CommitSubBatchSize))
        {
            // Perform synchronous FileInfo / File.Exists checks right before acquiring Claims so
            // slow storage or network mounts never stall interactive callers behind the lock.
            var unchangedOk = new Dictionary<int, bool>(subBatch.Length);
            var sourceExists = new Dictionary<int, bool>(subBatch.Length);
            var destExists = new Dictionary<int, bool>(subBatch.Length);
            var prevDestExists = new Dictionary<int, bool>(subBatch.Length);
            var subBatchShas = new HashSet<string>(StringComparer.Ordinal);

            foreach (var song in subBatch)
            {
                if (read.GetValueOrDefault(song.Id) is { } hashed)
                {
                    unchangedOk[song.Id] = AudioAssetRegistry.Unchanged(hashed)
                        && AudioAssetRegistry.IsIndexedFile(hashed, song);
                    subBatchShas.Add(hashed.Sha256);
                }
                else
                {
                    unchangedOk[song.Id] = true;
                }

                if (contentStoreShas.TryGetValue(song.Id, out var csSha))
                    subBatchShas.Add(csSha);

                if (song.AudioAssetId is not null || contentStoreShas.ContainsKey(song.Id))
                    sourceExists[song.Id] = File.Exists(song.SourcePath);

                if (!string.IsNullOrEmpty(song.DestinationPath))
                    destExists[song.Id] = File.Exists(song.DestinationPath);
                else if (song.IsSourceReleased && !string.IsNullOrEmpty(song.PreviousDestinationPath))
                    prevDestExists[song.Id] = File.Exists(song.PreviousDestinationPath);
            }

            using (await AudioAssetRegistry.ClaimAsync(ct))
            {
                // Hashing ran outside the claim. A report, an upgrade or a scan may have moved a row on
                // since: build only rows that are still candidates with the same file, and leave the rest
                // untouched for the next batch. A file that changed after it was indexed waits for the
                // scanner too: linking its hash would let the scanner take the new bytes for the indexed ones.
                var ids = subBatch.Select(s => s.Id).ToList();
                var current = (await LibraryBuildQuery.BuildCandidates(
                            db.Songs.IgnoreQueryFilters().AsNoTracking(),
                            LibraryBuildQuery.LyricsWaitCutoff(opts),
                            opts.MaxLibraryBuildAttempts,
                            opts.EnableBuildNeedsReview,
                            db.UpgradeRequests.IgnoreQueryFilters(),
                            hostedStorage: true)
                        .Where(s => ids.Contains(s.Id))
                        .Select(s => new { s.Id, s.SourcePath, s.FileSizeBytes, s.LastModifiedUtc, s.AudioAssetId, s.SourceReleasedAtUtc })
                        .ToListAsync(ct))
                    .ToDictionary(s => s.Id);
                var knownAssets = await AudioAssetRegistry.FindManyAsync(db, subBatchShas, ct);

                foreach (var song in subBatch)
                {
                    if (!current.TryGetValue(song.Id, out var now)
                        || now.SourcePath != song.SourcePath
                        || now.FileSizeBytes != song.FileSizeBytes
                        || now.LastModifiedUtc != song.LastModifiedUtc
                        || now.AudioAssetId != song.AudioAssetId
                        || now.SourceReleasedAtUtc != song.SourceReleasedAtUtc
                        || AudioAssetRegistry.IsRestampReserved(song.SourcePath)
                        || !unchangedOk[song.Id])
                    {
                        continue;
                    }

                    if (unreadable.ContainsKey(song.Id))
                    {
                        song.MarkBuildFailed(UnreadableFileError);
                        failed++;
                    }
                    else if (LinkPrepared(
                        db,
                        knownAssets,
                        verifiedStorage,
                        song,
                        read.GetValueOrDefault(song.Id),
                        contentStoreShas.GetValueOrDefault(song.Id),
                        sourceExists.GetValueOrDefault(song.Id),
                        destExists.GetValueOrDefault(song.Id),
                        prevDestExists.GetValueOrDefault(song.Id)))
                    {
                        song.MarkBuiltInPlace();
                        done++;
                    }
                    else
                    {
                        song.MarkBuildFailed(MissingFileError);
                        failed++;
                    }
                }
                await db.SaveChangesAsync(ct);
            }
        }

        var duration = DateTime.UtcNow - startedAt;
        logger.LogInformation(
            "Hosted library build run {RunId} complete: Total={Total}, Done={Done}, Failed={Failed}, Duration={Duration:F1}s",
            runId, songs.Count, done, failed, duration.TotalSeconds);
        metrics.RecordStageDuration("build", duration.TotalSeconds);
        metrics.RecordTerminal("built", done);
        metrics.RecordTerminal("build_failed", failed);
        // Rows skipped because they changed while hashing are not counted: they are picked up again by
        // the next sweep, and a batch that skipped them all must read as empty or the loop would spin.
        return new LibraryBuildBatchResult(done + failed, done, failed, duration);
    }

    /// <summary>
    /// A row whose source was released has only its destination copy: it plays from there, and the
    /// adoption job hashes it, throttled, in its own time (<see cref="AudioAssetAdoptionQueries.WhereAdoptable"/>).
    /// A content-store file is named by its hash and needs no read either.
    /// </summary>
    private bool NeedsRead(SongMetadata song)
        => song.AudioAssetId is null
           && !song.IsSourceReleased
           && !AudioAssetRegistry.IsRestampReserved(song.SourcePath)
           && registry.ContentStoreSha(song.SourcePath) is null;

    /// <summary>
    /// Gives the song an asset when its file is there to register, using pre-loaded assets and
    /// pre-checked disk facts so zero DB queries, hashing, or filesystem stats run under Claims.
    /// </summary>
    private bool LinkPrepared(
        MusicHoarderDbContext db,
        IDictionary<string, AudioAsset> knownAssets,
        IReadOnlyDictionary<string, bool> verifiedStorage,
        SongMetadata song,
        AudioFileFacts? facts,
        string? contentStoreSha,
        bool sourceExists,
        bool destExists,
        bool prevDestExists)
    {
        // A file at a released row's old source path is one the scanner has not read yet, not this song's.
        if (song.AudioAssetId is not null)
            return HasDestinationCopy(song, destExists, prevDestExists) || (sourceExists && !song.IsSourceReleased);

        if (!song.IsSourceReleased && contentStoreSha is not null && sourceExists)
        {
            if (knownAssets.TryGetValue(contentStoreSha, out var stored))
            {
                var storagePresent = !verifiedStorage.TryGetValue(stored.StoragePath, out var holds) || holds;
                registry.Link(song, stored, song.SourcePath, storagePresent);
                return true;
            }
        }

        if (facts is not null)
        {
            registry.LinkPrepared(db, knownAssets, verifiedStorage, song, facts);
            return true;
        }

        return HasDestinationCopy(song, destExists, prevDestExists);
    }

    /// <summary>
    /// A released row's only file is the copy an earlier folder-mode build made. A reset moved that
    /// path to <see cref="SongMetadata.PreviousDestinationPath"/>; it is the row's file again here.
    /// </summary>
    private static bool HasDestinationCopy(SongMetadata song, bool destExists, bool prevDestExists)
    {
        if (!string.IsNullOrEmpty(song.DestinationPath))
            return destExists;
        if (song.IsSourceReleased && !string.IsNullOrEmpty(song.PreviousDestinationPath) && prevDestExists)
        {
            song.DestinationPath = song.PreviousDestinationPath;
            return true;
        }
        return false;
    }
}
