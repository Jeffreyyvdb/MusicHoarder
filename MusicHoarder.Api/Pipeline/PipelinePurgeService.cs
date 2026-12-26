using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Pipeline;

public record PurgeResult(
    int SongsAffected,
    int FilesDeleted,
    int FilesFailed,
    int SpotifyMatchesCleared);

public interface IPipelinePurgeService
{
    Task<PurgeResult> ResetPostFingerprintAsync(Guid jobId, Guid ownerUserId, CancellationToken ct = default);
    Task<PurgeResult> PurgeAllAsync(Guid jobId, Guid ownerUserId, CancellationToken ct = default);
}

public class PipelinePurgeService(
    MusicHoarderDbContext db,
    IOptions<MusicEnricherOptions> options,
    ILibraryDestinationCleaner destinationCleaner,
    JobManager jobManager,
    PurgeStatusTracker tracker,
    StagedSourceReleaseTracker releaseTracker,
    Assets.AudioAssetRegistry assetRegistry,
    ILogger<PipelinePurgeService> logger) : IPipelinePurgeService
{
    private const int FileDeleteConcurrency = 4;
    private const int FileDeleteBatchSize = 200;

    private static readonly JobType[] PipelineSteps =
        [JobType.Scan, JobType.Fingerprint, JobType.Enrich, JobType.Build];

    public async Task<PurgeResult> ResetPostFingerprintAsync(Guid jobId, Guid ownerUserId, CancellationToken ct = default)
    {
        tracker.Start("post-fingerprint", jobId);
        var pausedHere = PausePipelineSteps();
        try
        {
            // A staged-source release verifies destination files right before deleting their sources;
            // it must not be mid-row while this deletes those destinations.
            await releaseTracker.CancelAndWaitAsync(ct);
            var destinationRoot = options.Value.DestinationDirectory;

            // Runs in a background scope with no HttpContext, so the per-user query filter would
            // resolve to Guid.Empty and match nothing. Scope explicitly to the requesting owner.
            var songs = await db.Songs
                .Include(s => s.ProviderAttempts)
                .IgnoreQueryFilters()
                .Where(s => s.OwnerUserId == ownerUserId && s.DeletedAtUtc == null)
                .ToListAsync(ct);

            // A released row's destination is its only copy: keep the file, and ResetPostFingerprint
            // keeps PreviousDestinationPath on such rows so the next build re-copies from it.
            // So is a copy that is itself the source of a song here: the song is built from it again.
            var sources = songs.Where(s => !s.IsSourceReleased).Select(s => s.SourcePath).ToHashSet(StringComparer.Ordinal);
            bool LosesFile(SongMetadata s) => !string.IsNullOrWhiteSpace(s.DestinationPath) && !s.IsSourceReleased && !sources.Contains(s.DestinationPath);
            var songsWithFiles = songs.Where(LosesFile).ToList();
            tracker.SetTotals(songs.Count, songsWithFiles.Count);

            var (filesDeleted, filesFailed) = await PurgeSongsAsync(
                songs, LosesFile, leaving: songsWithFiles, destinationRoot,
                batch =>
                {
                    foreach (var song in batch)
                        song.ResetPostFingerprint();
                }, ct);

            var matchesCleared = await ClearSpotifyMatchesAsync(ownerUserId, ct);

            await db.SaveChangesAsync(ct);

            tracker.Complete(matchesCleared);
            logger.LogInformation(
                "Reset post-fingerprint state for {SongCount} songs, deleted {FileCount} destination files ({FailedCount} failed), cleared {MatchCount} Spotify matches.",
                songs.Count, filesDeleted, filesFailed, matchesCleared);

            return new PurgeResult(songs.Count, filesDeleted, filesFailed, matchesCleared);
        }
        finally
        {
            foreach (var step in pausedHere) jobManager.ResumeStep(step);
        }
    }

    public async Task<PurgeResult> PurgeAllAsync(Guid jobId, Guid ownerUserId, CancellationToken ct = default)
    {
        tracker.Start("all", jobId);
        var pausedHere = PausePipelineSteps();
        try
        {
            await releaseTracker.CancelAndWaitAsync(ct);
            var destinationRoot = options.Value.DestinationDirectory;

            // Runs in a background scope with no HttpContext, so the per-user query filter would
            // resolve to Guid.Empty and match nothing. Scope explicitly to the requesting owner.
            // Hard delete includes soft-deleted rows, so no DeletedAtUtc predicate here.
            var songs = await db.Songs
                .IgnoreQueryFilters()
                .Where(s => s.OwnerUserId == ownerUserId)
                .ToListAsync(ct);
            static bool LosesFile(SongMetadata s) => !string.IsNullOrWhiteSpace(s.DestinationPath);
            tracker.SetTotals(songs.Count, songs.Count(LosesFile));

            var (filesDeleted, filesFailed) = await PurgeSongsAsync(
                songs, LosesFile, leaving: songs, destinationRoot, db.Songs.RemoveRange, ct);

            if (LibraryOwner.Owns(ownerUserId))
            {
                using var claim = await Assets.AudioAssetRegistry.ClaimAsync(ct);
                await Assets.AudioAssetRegistry.ReturnOwnerLeftFilesAsync(db, ct);
                await db.SaveChangesAsync(ct);
            }

            var matchesCleared = await ClearSpotifyMatchesAsync(ownerUserId, ct);

            await db.SaveChangesAsync(ct);

            tracker.Complete(matchesCleared);
            logger.LogInformation(
                "Purged all pipeline data: {SongCount} songs deleted, {FileCount} destination files removed ({FailedCount} failed), {MatchCount} Spotify matches cleared.",
                songs.Count, filesDeleted, filesFailed, matchesCleared);

            return new PurgeResult(songs.Count, filesDeleted, filesFailed, matchesCleared);
        }
        finally
        {
            foreach (var step in pausedHere) jobManager.ResumeStep(step);
        }
    }

    /// <summary>Pauses the steps that run, and returns them: one the admin had paused stays paused.</summary>
    private List<JobType> PausePipelineSteps()
    {
        var running = PipelineSteps.Where(step => !jobManager.IsStepPaused(step)).ToList();
        foreach (var step in running) jobManager.PauseStep(step);
        return running;
    }

    /// <summary>
    /// Deletes the library copies of the <paramref name="songs"/> that lose theirs, except a copy that is also
    /// a stored file a song outside <paramref name="leaving"/> plays, in any library, and changes the rows with
    /// <paramref name="update"/>. Each batch is checked, saved and deleted under one claim, so no song can be
    /// linked to a file between its check and its delete. The rows are saved before the files go: a purge that
    /// stops or fails can leave a file no song names, never a song that names a deleted file.
    /// </summary>
    private async Task<(int deleted, int failed)> PurgeSongsAsync(
        IReadOnlyList<SongMetadata> songs,
        Func<SongMetadata, bool> losesFile,
        IReadOnlyList<SongMetadata> leaving,
        string destinationRoot,
        Action<IEnumerable<SongMetadata>> update,
        CancellationToken ct)
    {
        var counters = new Counters();
        var leavingIds = leaving.Select(s => s.Id).ToHashSet();
        var handledIds = new HashSet<int>();
        var linked = songs.Where(s => s.AudioAssetId != null).ToLookup(s => s.AudioAssetId!.Value);
        var processed = 0;
        var held = new List<(int Id, string Path)>();
        foreach (var batch in songs.Chunk(FileDeleteBatchSize))
        {
            // A song in a later batch still holds its file: the run may be stopped before it gets there.
            handledIds.UnionWith(batch.Select(s => s.Id).Where(leavingIds.Contains));
            held.AddRange(await PurgeFilesAsync(batch.Where(losesFile).Select(s => (s.Id, s.DestinationPath!)).ToList(), () => update(batch)));
            processed += batch.Length;
            tracker.SetSongsProcessed(processed);
        }
        // What only a song of a later batch held is free now.
        foreach (var files in held.Chunk(FileDeleteBatchSize))
            await PurgeFilesAsync(files, () => { });
        return (counters.Deleted, counters.Failed);

        async Task<IEnumerable<(int Id, string Path)>> PurgeFilesAsync(IReadOnlyCollection<(int Id, string Path)> files, Action change)
        {
            using var claim = await Assets.AudioAssetRegistry.ClaimAsync(ct);
            var kept = await assetRegistry.PurgeForSongsAsync(db, files.Select(f => f.Path).ToList(), handledIds, ct);
            // The next build registers the source of a song whose stored file is gone, also of one handled before.
            foreach (var asset in db.AudioAssets.Local.Where(a => a.PurgedAtUtc != null).ToList())
                foreach (var song in linked[asset.Id])
                    song.AudioAssetId = null;
            change();
            await db.SaveChangesAsync(ct);
            await DeleteFilesAsync(files.Where(f => !kept.Contains(f.Path)), destinationRoot, counters);
            return files.Where(f => kept.Contains(f.Path));
        }
    }

    private async Task DeleteFilesAsync(
        IEnumerable<(int SongId, string Path)> files, string destinationRoot, Counters counters)
    {
        await Parallel.ForEachAsync(
            files,
            new ParallelOptions { MaxDegreeOfParallelism = FileDeleteConcurrency },
            (file, _) =>
            {
                try
                {
                    destinationCleaner.DeleteManagedPathAndPrune(file.Path, destinationRoot);
                    var d = Interlocked.Increment(ref counters.Deleted);
                    tracker.UpdateFilesProgress(d, Volatile.Read(ref counters.Failed));
                }
                catch (Exception ex)
                {
                    var f = Interlocked.Increment(ref counters.Failed);
                    tracker.UpdateFilesProgress(Volatile.Read(ref counters.Deleted), f);
                    logger.LogWarning(ex,
                        "Failed to delete destination file for song {SongId} at {Path}",
                        file.SongId, file.Path);
                }
                return ValueTask.CompletedTask;
            });
    }

    private async Task<int> ClearSpotifyMatchesAsync(Guid ownerUserId, CancellationToken ct)
    {
        var matches = await db.SpotifyTrackLibraryMatches
            .IgnoreQueryFilters()
            .Where(m => m.OwnerUserId == ownerUserId)
            .ToListAsync(ct);
        db.SpotifyTrackLibraryMatches.RemoveRange(matches);
        return matches.Count;
    }

    private sealed class Counters
    {
        public int Deleted;
        public int Failed;
    }
}
