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
        PausePipelineSteps();
        // A staged-source release verifies destination files right before deleting their sources;
        // it must not be mid-row while this deletes those destinations.
        await releaseTracker.CancelAndWaitAsync(ct);
        try
        {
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
            static bool LosesFile(SongMetadata s) => !string.IsNullOrWhiteSpace(s.DestinationPath) && !s.IsSourceReleased;
            var songsWithFiles = songs.Where(LosesFile).ToList();
            tracker.SetTotals(songs.Count, songsWithFiles.Count);

            var (filesDeleted, filesFailed) = await PurgeSongsAsync(
                songs, LosesFile, leaving: songsWithFiles, destinationRoot,
                batch =>
                {
                    foreach (var song in batch)
                    {
                        song.ResetPostFingerprint();
                        // Its stored file is gone: the next build registers the source again.
                        if (song.AudioAsset is { PurgedAtUtc: not null })
                            (song.AudioAsset, song.AudioAssetId) = (null, null);
                    }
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
            ResumePipelineSteps();
        }
    }

    public async Task<PurgeResult> PurgeAllAsync(Guid jobId, Guid ownerUserId, CancellationToken ct = default)
    {
        tracker.Start("all", jobId);
        PausePipelineSteps();
        await releaseTracker.CancelAndWaitAsync(ct);
        try
        {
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
            ResumePipelineSteps();
        }
    }

    private void PausePipelineSteps()
    {
        foreach (var step in PipelineSteps) jobManager.PauseStep(step);
    }

    private void ResumePipelineSteps()
    {
        foreach (var step in PipelineSteps) jobManager.ResumeStep(step);
    }

    /// <summary>
    /// Deletes the library copies of the <paramref name="songs"/> that lose theirs, except a copy that is also
    /// a stored file a song outside <paramref name="leaving"/> plays, in any library, and changes the rows with
    /// <paramref name="update"/>. Each batch is checked, marked purged and deleted under one claim, so no song
    /// can be linked to a file between its check and its delete. Its rows are saved right after, and a batch
    /// that started deleting is finished: a purge that is stopped leaves no row that names a deleted file.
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
        var processed = 0;
        foreach (var batch in songs.Chunk(FileDeleteBatchSize))
        {
            using var claim = await Assets.AudioAssetRegistry.ClaimAsync(ct);
            var files = batch.Where(losesFile).ToList();
            var kept = await assetRegistry.PurgeForSongsAsync(
                db, files.Select(s => s.DestinationPath!).ToList(), leavingIds, ct);
            await db.SaveChangesAsync(ct);
            await DeleteFilesAsync(files.Where(s => !kept.Contains(s.DestinationPath!)), destinationRoot, counters);
            update(batch);
            await db.SaveChangesAsync(CancellationToken.None);
            processed += batch.Length;
            tracker.SetSongsProcessed(processed);
        }
        return (counters.Deleted, counters.Failed);
    }

    private async Task DeleteFilesAsync(
        IEnumerable<SongMetadata> songs, string destinationRoot, Counters counters)
    {
        await Parallel.ForEachAsync(
            songs,
            new ParallelOptions { MaxDegreeOfParallelism = FileDeleteConcurrency },
            (song, _) =>
            {
                try
                {
                    destinationCleaner.DeleteManagedPathAndPrune(song.DestinationPath!, destinationRoot);
                    var d = Interlocked.Increment(ref counters.Deleted);
                    tracker.UpdateFilesProgress(d, Volatile.Read(ref counters.Failed));
                }
                catch (Exception ex)
                {
                    var f = Interlocked.Increment(ref counters.Failed);
                    tracker.UpdateFilesProgress(Volatile.Read(ref counters.Deleted), f);
                    logger.LogWarning(ex,
                        "Failed to delete destination file for song {SongId} at {Path}",
                        song.Id, song.DestinationPath);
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
