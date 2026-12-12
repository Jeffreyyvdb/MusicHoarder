using System.IO.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

public enum SongReportOutcome
{
    Reported,
    NotFound,

    /// <summary>The song's file sits in the owner's own source library, which MusicHoarder never deletes from.</summary>
    NotRemovable,

    /// <summary>The downloaded file could not be deleted; nothing was changed.</summary>
    DeleteFailed,
}

public sealed record SongReportResult(SongReportOutcome Outcome, SongReport? Report = null, string? Message = null);

/// <summary>
/// "This download is wrong": records a <see cref="SongReport"/> and, when asked, takes the song out of
/// the library.
/// <para>
/// Removal has to stick, which a bare <see cref="SongMetadata.SoftDelete"/> does not: the scanner
/// treats a file whose row is soft-deleted as new and brings the row back. So the downloaded file is
/// deleted too, and that is only allowed for files MusicHoarder put there itself — the download
/// staging and slskd directories, as <c>UpgradeMergeService</c> decides. A file in the owner's source
/// library is never touched (the non-destructive rule), so such a song can be reported but not removed
/// here. The file goes first and the row after: a scan that lands in between reads the missing file as
/// a deletion, which is the same outcome.
/// </para>
/// <para>
/// The wishlist items that pointed at the song become parked failures carrying the reason, rather than
/// staying "Downloaded": the track is no longer in the library, a parked failure is not retried on its
/// own (album completion reads it as a tombstone, and a playlist sync keeps the existing row), and the
/// wishlist's Retry is there for a person who wants another attempt.
/// </para>
/// </summary>
public class SongReportService(
    MusicHoarderDbContext db,
    IFileSystem fileSystem,
    ILibraryDestinationCleaner destinationCleaner,
    IOptions<MusicEnricherOptions> options,
    IOptionsMonitor<SlskdOptions> slskdOptions,
    Assets.AudioAssetRegistry assetRegistry,
    ILogger<SongReportService> logger)
{
    public const string WishlistReportedError = "Reported as a wrong download and removed from the library.";

    private readonly record struct WishlistItemSnapshot(
        WishlistItem Item,
        WishlistItemStatus Status,
        DateTime? NextAttemptAtUtc,
        string? LastError,
        int? DownloadedSongId,
        string? DownloadedFilePath,
        string? DownloadedVideoFilePath,
        DateTime UpdatedAtUtc);

    public async Task<SongReportResult> ReportAsync(
        Guid ownerId, int songId, SongReportReason reason, string? note, bool remove, CancellationToken ct)
    {
        if (!remove)
            return await ReportOnlyAsync(ownerId, songId, reason, note, ct);

        // Removal may delete a file an asset stores. Hold ClaimAsync only for the DB reads, purge
        // check, and state commit so concurrent downloads cannot save a request for the file in
        // between and outlive the removal, then perform all disk deletions outside the lock.
        SongMetadata? song;
        SongReport report;
        string? destinationPath = null;
        string? videoFilePath = null;
        SongMusicVideo? removedVideo = null;
        var purgedAssets = new List<AudioAsset>();
        var itemSnapshots = new List<WishlistItemSnapshot>();
        bool needsSourceDelete;

        using (await Assets.AudioAssetRegistry.ClaimAsync(ct))
        {
            song = await db.Songs
                .FirstOrDefaultAsync(s => s.Id == songId && s.OwnerUserId == ownerId && s.DeletedAtUtc == null, ct);
            if (song is null)
                return new SongReportResult(SongReportOutcome.NotFound, Message: $"Song {songId} not found.");

            // A request that fetched the same file but is not linked to a song yet goes too: still naming
            // the file, it would claim the bytes back for this library once anyone stores them there again.
            var items = await db.WishlistItems
                .Where(w => w.OwnerUserId == ownerId
                    && (w.DownloadedSongId == song.Id
                        || (w.DownloadedSongId == null && w.DownloadedFilePath == song.SourcePath)))
                .ToListAsync(ct);
            var fetcher = PickFetcher(song, items);

            var now = DateTime.UtcNow;
            report = Snapshot(ownerId, song, fetcher, reason, note, now);

            var sourceIsManaged = IsManaged(song.SourcePath);
            if (song.SourceReleasedAtUtc is null && !sourceIsManaged)
            {
                return new SongReportResult(SongReportOutcome.NotRemovable, Message:
                    "This file is in your own music folder, which MusicHoarder never deletes from. "
                    + "Delete it there and the next scan drops it from the library.");
            }

            // A stored file another song plays stays, and so does this song: deleting the row alone
            // would only have the next scan bring it back.
            if (song.SourceReleasedAtUtc is null
                && !await assetRegistry.TryPurgeForSongAsync(db, song.SourcePath, song.Id, purgedAssets, ct))
            {
                return new SongReportResult(SongReportOutcome.NotRemovable, Message:
                    "Another song plays this same stored file, so it was left in the library.");
            }

            needsSourceDelete = song.SourceReleasedAtUtc is null;
            destinationPath = song.DestinationPath;

            // Its music video was fetched for the same wrong download.
            removedVideo = await db.SongMusicVideos.FirstOrDefaultAsync(v => v.SongId == song.Id, ct);
            if (removedVideo is not null)
            {
                videoFilePath = removedVideo.FilePath;
                db.SongMusicVideos.Remove(removedVideo);
            }

            song.SoftDelete();
            report.RemovedAtUtc = now;

            foreach (var item in items)
            {
                itemSnapshots.Add(new WishlistItemSnapshot(
                    item, item.Status, item.NextAttemptAtUtc, item.LastError,
                    item.DownloadedSongId, item.DownloadedFilePath, item.DownloadedVideoFilePath,
                    item.UpdatedAtUtc));
                item.Status = WishlistItemStatus.Failed;
                item.NextAttemptAtUtc = null;
                item.LastError = WishlistReportedError;
                item.DownloadedSongId = null;
                item.DownloadedFilePath = null;
                item.DownloadedVideoFilePath = null;
                item.UpdatedAtUtc = now;
            }

            db.SongReports.Add(report);
            await db.SaveChangesAsync(ct);
        }

        // Delete the staged/stored source file outside ClaimAsync. If deletion fails, restore the
        // purge mark, song, wishlist items, and video row so nothing was changed.
        if (needsSourceDelete && !TryDelete(song.SourcePath))
        {
            using (await Assets.AudioAssetRegistry.ClaimAsync(CancellationToken.None))
            {
                foreach (var asset in purgedAssets)
                    asset.PurgedAtUtc = null;
                song.DeletedAtUtc = null;
                foreach (var snap in itemSnapshots)
                {
                    snap.Item.Status = snap.Status;
                    snap.Item.NextAttemptAtUtc = snap.NextAttemptAtUtc;
                    snap.Item.LastError = snap.LastError;
                    snap.Item.DownloadedSongId = snap.DownloadedSongId;
                    snap.Item.DownloadedFilePath = snap.DownloadedFilePath;
                    snap.Item.DownloadedVideoFilePath = snap.DownloadedVideoFilePath;
                    snap.Item.UpdatedAtUtc = snap.UpdatedAtUtc;
                }
                if (removedVideo is not null)
                {
                    removedVideo.Id = 0;
                    db.SongMusicVideos.Add(removedVideo);
                }
                db.SongReports.Remove(report);
                await db.SaveChangesAsync(CancellationToken.None);
            }

            return new SongReportResult(SongReportOutcome.DeleteFailed, Message:
                "The downloaded file could not be deleted, so the song was left in the library.");
        }

        // The library copy. Only ever under the destination root (the cleaner refuses anything
        // else), and a failure leaves an orphan file rather than a song that comes back.
        if (!string.IsNullOrWhiteSpace(destinationPath))
        {
            try
            {
                destinationCleaner.DeleteManagedPathAndPrune(destinationPath, options.Value.DestinationDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Report of song {SongId}: could not delete the library copy {Path}",
                    song.Id, LogSanitizer.ForLog(destinationPath));
            }
        }

        if (videoFilePath is not null)
        {
            TryDelete(videoFilePath);
            TryDelete(fileSystem.Path.ChangeExtension(videoFilePath, ".jpg"));
        }

        logger.LogInformation(
            "Song {SongId} reported as {Reason} (provider {Provider}, removed {Removed})",
            song.Id, reason, report.DownloadProvider ?? "none", report.RemovedAtUtc is not null);

        return new SongReportResult(SongReportOutcome.Reported, report);
    }

    private async Task<SongReportResult> ReportOnlyAsync(
        Guid ownerId, int songId, SongReportReason reason, string? note, CancellationToken ct)
    {
        var song = await db.Songs
            .FirstOrDefaultAsync(s => s.Id == songId && s.OwnerUserId == ownerId && s.DeletedAtUtc == null, ct);
        if (song is null)
            return new SongReportResult(SongReportOutcome.NotFound, Message: $"Song {songId} not found.");

        var items = await db.WishlistItems
            .Where(w => w.OwnerUserId == ownerId
                && (w.DownloadedSongId == song.Id
                    || (w.DownloadedSongId == null && w.DownloadedFilePath == song.SourcePath)))
            .ToListAsync(ct);
        var fetcher = PickFetcher(song, items);

        var now = DateTime.UtcNow;
        var report = Snapshot(ownerId, song, fetcher, reason, note, now);

        db.SongReports.Add(report);
        await db.SaveChangesAsync(ct);

        logger.LogInformation(
            "Song {SongId} reported as {Reason} (provider {Provider}, removed {Removed})",
            song.Id, reason, report.DownloadProvider ?? "none", report.RemovedAtUtc is not null);

        return new SongReportResult(SongReportOutcome.Reported, report);
    }

    // The item that fetched this file, when several point at the song (one Downloaded, others
    // SkippedOwned because the track was already here when they synced).
    private static WishlistItem? PickFetcher(SongMetadata song, List<WishlistItem> items) =>
        items.FirstOrDefault(w => w.DownloadedSongId == song.Id && w.DownloadedFilePath == song.SourcePath)
        ?? items.FirstOrDefault(w => w.DownloadedFilePath == song.SourcePath)
        ?? items.FirstOrDefault(w => w.Status == WishlistItemStatus.Downloaded)
        ?? items.OrderBy(w => w.Id).FirstOrDefault();

    private static SongReport Snapshot(
        Guid ownerId, SongMetadata song, WishlistItem? item, SongReportReason reason, string? note, DateTime now) => new()
        {
            OwnerUserId = ownerId,
            SongId = song.Id,
            Reason = reason,
            Note = Clip(string.IsNullOrWhiteSpace(note) ? null : note.Trim(), 1000),
            Title = Clip(song.Title, 512),
            Artist = Clip(song.Artist, 512),
            Album = Clip(song.Album, 512),
            DurationMs = song.DurationMs ?? (song.DurationSeconds is { } seconds ? seconds * 1000 : null),
            FileName = Clip(song.FileName, 512),
            MatchedBy = Clip(song.MatchedBy, 64),
            MatchConfidence = song.MatchConfidence,
            WishlistItemId = item?.Id,
            Origin = item?.Origin,
            RequestedTitle = Clip(item?.Title, 512),
            RequestedArtist = Clip(item?.Artist, 512),
            RequestedAlbum = Clip(item?.Album, 512),
            RequestedDurationMs = item is { DurationMs: > 0 } ? item.DurationMs : null,
            SpotifyTrackId = item?.SpotifyTrackId,
            DeezerTrackId = item?.DeezerTrackId,
            Isrc = item?.Isrc ?? Clip(song.Isrc, 32),
            DownloadProvider = item?.DownloadProvider,
            DownloadedSourceId = item?.DownloadedSourceId,
            SourceUrl = item?.SourceUrl,
            CreatedAtUtc = now,
        };

    /// <summary>A file MusicHoarder wrote itself, and so may delete.</summary>
    private bool IsManaged(string path)
    {
        var roots = new[] { options.Value.DownloadDirectory, slskdOptions.CurrentValue.DownloadsDirectory };
        return roots.Any(root => !string.IsNullOrWhiteSpace(root) && SongOriginResolver.IsUnder(path, root));
    }

    private bool TryDelete(string path)
    {
        try
        {
            if (fileSystem.File.Exists(path))
                fileSystem.File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete {Path}", LogSanitizer.ForLog(path));
            return false;
        }
    }

    private static string? Clip(string? value, int maxLength)
        => value is null || value.Length <= maxLength ? value : value[..maxLength];
}
