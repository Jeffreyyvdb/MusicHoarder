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
            var songsWithFiles = songs
                .Where(s => !string.IsNullOrWhiteSpace(s.DestinationPath) && !s.IsSourceReleased)
                .ToList();
            tracker.SetTotals(songs.Count, songsWithFiles.Count);

            var (filesDeleted, filesFailed) = await DeleteDestinationFilesAsync(songsWithFiles, songsWithFiles, destinationRoot, ct);

            foreach (var song in songs) song.ResetPostFingerprint();
            tracker.SetSongsProcessed(songs.Count);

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
            var songsWithFiles = songs.Where(s => !string.IsNullOrWhiteSpace(s.DestinationPath)).ToList();
            tracker.SetTotals(songs.Count, songsWithFiles.Count);

            var (filesDeleted, filesFailed) = await DeleteDestinationFilesAsync(songsWithFiles, songs, destinationRoot, ct);

            var matchesCleared = await ClearSpotifyMatchesAsync(ownerUserId, ct);

            db.Songs.RemoveRange(songs);
            tracker.SetSongsProcessed(songs.Count);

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
    /// Deletes the library copies of <paramref name="songs"/>, except a copy that is also a stored file a
    /// song outside <paramref name="leaving"/> plays, in any library. Each batch is checked, marked purged
    /// and deleted under one claim, so no song can be linked to a file between its check and its delete.
    /// </summary>
    private async Task<(int deleted, int failed)> DeleteDestinationFilesAsync(
        IReadOnlyList<SongMetadata> songs,
        IReadOnlyList<SongMetadata> leaving,
        string destinationRoot,
        CancellationToken ct)
    {
        var counters = new Counters();
        var leavingIds = leaving.Select(s => s.Id).ToHashSet();
        foreach (var batch in songs.Chunk(FileDeleteBatchSize))
        {
            using var claim = await Assets.AudioAssetRegistry.ClaimAsync(ct);
            var kept = await assetRegistry.PurgeForSongsAsync(
                db, batch.Select(s => s.DestinationPath!).ToList(), leavingIds, ct);
            await db.SaveChangesAsync(ct);
            await DeleteFilesAsync(batch.Where(s => !kept.Contains(s.DestinationPath!)), destinationRoot, counters, ct);
        }
        return (counters.Deleted, counters.Failed);
    }

    private async Task DeleteFilesAsync(
        IEnumerable<SongMetadata> songs, string destinationRoot, Counters counters, CancellationToken ct)
    {
        await Parallel.ForEachAsync(
            songs,
            new ParallelOptions { MaxDegreeOfParallelism = FileDeleteConcurrency, CancellationToken = ct },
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
