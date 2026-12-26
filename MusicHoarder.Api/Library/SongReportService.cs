using System.IO.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Library;

public enum SongReportOutcome
{
    Reported,
    NotFound,

    /// <summary>The song's file sits in the owner's own source library, which MusicHoarder never deletes from.</summary>
    NotRemovable,

    /// <summary>The downloaded file could not be deleted; nothing was changed.</summary>
    DeleteFailed,

    /// <summary>The account has no room for the replacement request; nothing was changed.</summary>
    QuotaFull,
}

/// <param name="ReplacementItemId">The wishlist item queued to fetch the track again.</param>
/// <param name="Room">The full quota, for <see cref="SongReportOutcome.QuotaFull"/>.</param>
public sealed record SongReportResult(
    SongReportOutcome Outcome, SongReport? Report = null, string? Message = null,
    int? ReplacementItemId = null, QuotaRoom? Room = null);

/// <summary>
/// "This download is wrong": records a <see cref="SongReport"/> and, when asked, takes the song out of
/// the library and queues the track again.
/// <para>
/// For the library owner, removal has to stick, which a bare <see cref="SongMetadata.SoftDelete"/> does
/// not: the scanner treats a file whose row is soft-deleted as new and brings the row back. So the
/// downloaded file is deleted too, and that is only allowed for files MusicHoarder put there itself — the
/// download staging and slskd directories, as <c>UpgradeMergeService</c> decides. A file in the owner's
/// source library is never touched (the non-destructive rule), so such a song can be reported but not
/// removed here. The file goes first and the row after: a scan that lands in between reads the missing
/// file as a deletion, which is the same outcome.
/// </para>
/// <para>
/// For anybody else only their row goes. No scan brings it back, and the stored file belongs to every
/// library that plays it.
/// </para>
/// <para>
/// The wishlist items that pointed at the song become parked failures carrying the reason, rather than
/// staying "Downloaded": the track is no longer in the library, a parked failure is not retried on its
/// own (album completion reads it as a tombstone, and a playlist sync keeps the existing row), and the
/// wishlist's Retry is there for a person who wants another attempt. A replacement queues the item that
/// fetched the song at once; <see cref="ReportedSources"/> keeps it from fetching the same file. The like,
/// plays and playlist places stay on the removed row until <see cref="ReplacedSongState"/> moves them.
/// </para>
/// </summary>
public class SongReportService(
    MusicHoarderDbContext db,
    IFileSystem fileSystem,
    ILibraryDestinationCleaner destinationCleaner,
    IOptionsMonitor<MusicEnricherOptions> options,
    IOptionsMonitor<SlskdOptions> slskdOptions,
    Assets.AudioAssetRegistry assetRegistry,
    ReplacedSongState replacedState,
    ILogger<SongReportService> logger)
{
    public const string WishlistReportedError = "Reported as a wrong download and removed from the library.";

    /// <summary>
    /// How long the reporter's other requests for the track wait after a replacement was queued. By then the
    /// new song is in the library, and they link to it instead of fetching it again.
    /// </summary>
    private static readonly TimeSpan OtherRequestsWait = TimeSpan.FromHours(1);

    public Task<SongReportResult> ReportAsync(
        Guid ownerId, int songId, SongReportReason reason, string? note, bool remove, CancellationToken ct) =>
        ReportAsync(ownerId, songId, reason, note, remove, replacementFor: null, ct);

    /// <summary>Reports the song, removes it and asks for the track again within the caller's request quota.</summary>
    public Task<SongReportResult> ReplaceAsync(
        QuotaHolder holder, int songId, SongReportReason reason, string? note, CancellationToken ct) =>
        ReportAsync(holder.OwnerId, songId, reason, note, remove: true, replacementFor: holder, ct);

    private async Task<SongReportResult> ReportAsync(
        Guid ownerId, int songId, SongReportReason reason, string? note, bool remove, QuotaHolder? replacementFor,
        CancellationToken ct)
    {
        // Lock order as in the download worker: the account's requests before the stored files.
        using var requestClaim = replacementFor is null
            ? null
            : await WishlistDownloadProcessor.LockClaimsAsync(ownerId, ct);
        using var admission = replacementFor is { } holder
            ? await MemberQuotas.AdmitRequestsAsync(db, options.CurrentValue, holder, ct)
            : null;
        // Removal may delete a file an asset stores. The claim is held from before the requests are read
        // until the purge mark is saved, so a download of the same bytes cannot save a request for the
        // file in between and outlive the removal.
        using var assetClaim = remove ? await Assets.AudioAssetRegistry.ClaimAsync(ct) : null;

        var (song, items) = await LoadAsync(ownerId, songId, ct);
        if (remove && song is not null && items.Any(w => w.ReplacesSongId is { } earlier && earlier != songId))
        {
            // The song is itself a replacement that has not been given the state of the one before it.
            foreach (var item in items)
                item.DownloadedSongId = songId;
            await db.SaveChangesAsync(ct);
            await replacedState.MoveArrivedAsync(ct, ownerId);
            db.ChangeTracker.Clear();
            (song, items) = await LoadAsync(ownerId, songId, ct);
        }
        if (song is null)
            return new SongReportResult(SongReportOutcome.NotFound, Message: $"Song {songId} not found.");

        // The item that fetched this file, when several point at the song (one Downloaded, others
        // SkippedOwned because the track was already here when they synced).
        var fetcher = items.FirstOrDefault(w => w.DownloadedSongId == song.Id && w.DownloadedFilePath == song.SourcePath)
            ?? items.FirstOrDefault(w => w.DownloadedFilePath == song.SourcePath)
            ?? items.FirstOrDefault(w => w.Status == WishlistItemStatus.Downloaded)
            ?? items.OrderBy(w => w.Id).FirstOrDefault();

        if (admission is { Room.IsFull: true } && (fetcher is null || MemberQuotas.RequeueAdds(fetcher)))
            return new SongReportResult(SongReportOutcome.QuotaFull, Room: admission.Room);

        var now = DateTime.UtcNow;
        var report = Snapshot(ownerId, song, fetcher, reason, note, now);
        if (report.DownloadProvider is null)
            (report.DownloadProvider, report.DownloadedSourceId) = await OriginOfStoredFileAsync(song, ct);

        WishlistItem? replacement = null;
        if (remove)
        {
            if (LibraryOwner.Owns(ownerId) && await DeleteFilesAsync(song, ct) is { } refusal)
                return refusal;

            song.SoftDelete();
            report.RemovedAtUtc = now;
            report.ReplacementRequested = replacementFor is not null;

            // Requests that were still to deliver a copy of this song (it was a replacement itself) forget it too.
            if (replacementFor is null)
                foreach (var item in await db.WishlistItems.Where(w => w.OwnerUserId == ownerId && w.ReplacesSongId == song.Id).ToListAsync(ct))
                    item.ReplacesSongId = null;

            // A request that waits counts as outstanding, so without room for it, it stays put until retried by hand.
            var spare = (admission?.Room.Remaining ?? 0) - (fetcher is null || MemberQuotas.RequeueAdds(fetcher) ? 1 : 0);
            foreach (var item in items)
            {
                var waits = replacementFor is not null
                    && (item == fetcher || !MemberQuotas.RequeueAdds(item) || spare-- > 0);
                item.Status = WishlistItemStatus.Failed;
                item.NextAttemptAtUtc = waits ? now + OtherRequestsWait : null;
                item.LastError = WishlistReportedError;
                item.DownloadedSongId = null;
                // When the move above failed, the older song's state is worth more than what this one gathered since.
                item.ReplacesSongId = replacementFor is null ? null : item.ReplacesSongId ?? song.Id;
                item.DownloadedFilePath = null;
                item.DownloadedVideoFilePath = null;
                item.UpdatedAtUtc = now;
            }

            if (replacementFor is not null)
                replacement = QueueReplacement(ownerId, song, fetcher, now);
        }

        db.SongReports.Add(report);
        await db.SaveChangesAsync(ct);
        if (replacement is not null && report.WishlistItemId != replacement.Id)
        {
            report.WishlistItemId = replacement.Id;
            await db.SaveChangesAsync(CancellationToken.None);
        }

        logger.LogInformation(
            "Song {SongId} reported as {Reason} (provider {Provider}, removed {Removed}, replacement {Replacement})",
            song.Id, reason, report.DownloadProvider ?? "none", report.RemovedAtUtc is not null, replacement?.Id);

        return new SongReportResult(SongReportOutcome.Reported, report, ReplacementItemId: replacement?.Id);
    }

    /// <summary>
    /// The song and the requests that go with it. A request that fetched the same file but is not linked to a
    /// song yet is one: still naming the file, it would claim the bytes back for this library once anyone
    /// stores them there again.
    /// </summary>
    private async Task<(SongMetadata? Song, List<WishlistItem> Items)> LoadAsync(Guid ownerId, int songId, CancellationToken ct)
    {
        var song = await db.Songs
            .FirstOrDefaultAsync(s => s.Id == songId && s.OwnerUserId == ownerId && s.DeletedAtUtc == null, ct);
        return (song, song is null
            ? []
            : await db.WishlistItems
                .Where(w => w.OwnerUserId == ownerId
                    && (w.DownloadedSongId == song.Id
                        || (w.DownloadedSongId == null && w.DownloadedFilePath == song.SourcePath)))
                .ToListAsync(ct));
    }

    /// <summary>Deletes what MusicHoarder stored for the library owner's song. Null when the song may go.</summary>
    private async Task<SongReportResult?> DeleteFilesAsync(SongMetadata song, CancellationToken ct)
    {
        if (song.SourceReleasedAtUtc is null && !IsManaged(song.SourcePath))
        {
            return new SongReportResult(SongReportOutcome.NotRemovable, Message:
                "This file is in your own music folder, which MusicHoarder never deletes from. "
                + "Delete it there and the next scan drops it from the library.");
        }

        // A stored file another song plays stays. The reporter is not told: it would show that somebody else
        // has the song. The mark keeps the next scan from bringing the library owner's song back from it.
        var fileIsShared = song.SourceReleasedAtUtc is null
            && !await assetRegistry.TryPurgeForSongAsync(db, song.SourcePath, song.Id, ct);
        if (fileIsShared)
        {
            var path = Assets.AudioAssetRegistry.NormalizePath(song.SourcePath);
            foreach (var asset in await db.AudioAssets.Where(a => a.Id == song.AudioAssetId || a.StoragePath == path).ToListAsync(ct))
                Assets.AudioAssetRegistry.MarkLeft(asset, path);
        }

        // The staged download first: if it stays, the next scan brings the song back, so a failure
        // here changes nothing at all.
        if (song.SourceReleasedAtUtc is null && !fileIsShared && !TryDelete(song.SourcePath))
        {
            return new SongReportResult(SongReportOutcome.DeleteFailed, Message:
                "The downloaded file could not be deleted, so the song was left in the library.");
        }

        // The library copy, unless it is a stored file another song plays too. The scanner never reads
        // the destination root, so the song stays gone with the file left there. Only ever under that
        // root (the cleaner refuses anything else), and a failure leaves an orphan file rather than a
        // song that comes back.
        if (!string.IsNullOrWhiteSpace(song.DestinationPath)
            && await assetRegistry.TryPurgeForSongAsync(db, song.DestinationPath, song.Id, ct))
        {
            try
            {
                destinationCleaner.DeleteManagedPathAndPrune(song.DestinationPath, options.CurrentValue.DestinationDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Report of song {SongId}: could not delete the library copy {Path}",
                    song.Id, LogSanitizer.ForLog(song.DestinationPath));
            }
        }

        // Its music video was fetched for the same wrong download.
        var video = await db.SongMusicVideos.FirstOrDefaultAsync(v => v.SongId == song.Id && v.PurgedAtUtc == null, ct);
        if (video is not null)
        {
            if (video.FilePath is not null)
            {
                TryDelete(video.FilePath);
                TryDelete(fileSystem.Path.ChangeExtension(video.FilePath, ".jpg"));
            }
            db.SongMusicVideos.Remove(video);
        }

        return null;
    }

    /// <summary>
    /// Queues the track the song was downloaded for: the item that fetched it, or a new one when the
    /// account has removed that. The exact upload is dropped, since that is what was wrong.
    /// </summary>
    private WishlistItem QueueReplacement(Guid ownerId, SongMetadata song, WishlistItem? fetcher, DateTime now)
    {
        if (fetcher is null)
        {
            // The names it was asked for under, before a match changed them. No length: it is the wrong file's.
            var captured = song.OriginalMetadataCaptured;
            var title = (captured ? song.OriginalTitle : song.Title).NullIfBlank() ?? song.FileName;
            fetcher = new WishlistItem
            {
                OwnerUserId = ownerId,
                Title = title.Truncate(512)!,
                Artist = (captured ? song.OriginalArtist : song.Artist).Truncate(512) ?? "",
                Album = DownloadTagWriter.ResolveAlbum(captured ? song.OriginalAlbum : song.Album, title).Truncate(512),
                Isrc = (captured ? song.OriginalIsrc : song.Isrc).Truncate(32),
                CreatedAtUtc = now,
                ReplacesSongId = song.Id,
            };
            db.WishlistItems.Add(fetcher);
        }

        fetcher.Requeue(now);
        fetcher.SourceUrl = null;
        return fetcher;
    }

    /// <summary>
    /// Where the file of a song nobody downloaded for this account came from: a stored file reused for it was
    /// fetched for another one. Kept on the report so the same source is not asked again, and never shown to
    /// the reporter.
    /// </summary>
    private async Task<(string? Provider, string? SourceId)> OriginOfStoredFileAsync(SongMetadata song, CancellationToken ct)
    {
        // By path too: a song has no stored file of its own on record until it has been built.
        var assetId = song.AudioAssetId;
        var origin = await db.WishlistItems
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(w => w.DownloadProvider != null
                && (w.DownloadedFilePath == song.SourcePath
                    || db.Songs.IgnoreQueryFilters().Any(s => s.Id == w.DownloadedSongId
                        && (s.SourcePath == song.SourcePath || (assetId != null && s.AudioAssetId == assetId)))))
            .OrderBy(w => w.Id)
            .Select(w => new { w.DownloadProvider, w.DownloadedSourceId })
            .FirstOrDefaultAsync(ct);
        return (origin?.DownloadProvider, origin?.DownloadedSourceId);
    }

    private static SongReport Snapshot(
        Guid ownerId, SongMetadata song, WishlistItem? item, SongReportReason reason, string? note, DateTime now) => new()
        {
            OwnerUserId = ownerId,
            SongId = song.Id,
            Reason = reason,
            Note = note.TrimToNull().Truncate(1000),
            Title = song.Title.Truncate(512),
            Artist = song.Artist.Truncate(512),
            Album = song.Album.Truncate(512),
            DurationMs = song.DurationMs ?? (song.DurationSeconds is { } seconds ? seconds * 1000 : null),
            FileName = song.FileName.Truncate(512),
            MatchedBy = song.MatchedBy.Truncate(64),
            MatchConfidence = song.MatchConfidence,
            WishlistItemId = item?.Id,
            Origin = item?.Origin,
            RequestedTitle = item?.Title.Truncate(512),
            RequestedArtist = item?.Artist.Truncate(512),
            RequestedAlbum = item?.Album.Truncate(512),
            RequestedDurationMs = item is { DurationMs: > 0 } ? item.DurationMs : null,
            SpotifyTrackId = item?.SpotifyTrackId,
            DeezerTrackId = item?.DeezerTrackId,
            Isrc = item?.Isrc ?? song.Isrc.Truncate(32),
            DownloadProvider = item?.DownloadProvider,
            DownloadedSourceId = item?.DownloadedSourceId,
            SourceUrl = item?.SourceUrl,
            CreatedAtUtc = now,
        };

    /// <summary>A file MusicHoarder wrote itself, and so may delete.</summary>
    private bool IsManaged(string path)
    {
        var roots = new[] { options.CurrentValue.DownloadDirectory, slskdOptions.CurrentValue.DownloadsDirectory };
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
}
