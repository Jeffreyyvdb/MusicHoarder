using System.IO.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;
using Npgsql;

namespace MusicHoarder.Api.Assets;

public enum UnusedFileKind
{
    Audio = 0,
    Video = 1,
}

public enum UnusedFileSort
{
    Size,
    LastUsed,
}

/// <summary>A stored file no live library row uses.</summary>
public sealed record UnusedFile(
    UnusedFileKind Kind,
    int Id,
    string? Title,
    string? Artist,
    string FileName,
    long SizeBytes,
    DateTime LastUsedAtUtc,
    string? LastOwner);

/// <summary><paramref name="Total"/> and <paramref name="TotalBytes"/> cover every unused file, not just this page.</summary>
public sealed record UnusedFilesPage(IReadOnlyList<UnusedFile> Files, int Total, long TotalBytes);

/// <summary>
/// A file as it was listed. A music video row can hold another clip by the time it is deleted, which
/// <paramref name="FileName"/> (unique per fetch) tells; an audio file's id always stands for the same bytes.
/// </summary>
public readonly record struct UnusedFileRef(UnusedFileKind Kind, int Id, string FileName);

/// <summary>
/// What a deletion did. <paramref name="InUse"/> counts files something started to use since they were
/// listed; <paramref name="Failed"/> those that could not be deleted, or whose row holds another file now. Both stay.
/// </summary>
public sealed record UnusedFileDeletion(int Deleted, long DeletedBytes, int InUse, int Failed);

/// <summary>
/// The stored audio files (<see cref="AudioAsset"/>) and music video files (<see cref="SongMusicVideo"/>)
/// that no live library row uses, and their deletion. Nothing calls the deletion on its own: files are
/// kept until an admin picks them.
/// <para>
/// A file is used while a live song plays it in any of the ways
/// <see cref="AudioAssetRegistry.PurgeForSongsAsync"/> knows, or while a download or upgrade that fetched
/// it has not become a song yet. A video is also used while its row is being fetched. The listing and the
/// checks around a deletion ask the same SQL.
/// </para>
/// </summary>
public sealed class UnusedFiles(
    MusicHoarderDbContext db,
    AudioAssetRegistry registry,
    IFileSystem fileSystem,
    IOptionsMonitor<MusicEnricherOptions> options,
    IOptionsMonitor<SyncOptions> syncOptions,
    TimeProvider time,
    ILogger<UnusedFiles> logger)
{
    /// <summary>Files per batch: claim-and-mark and finalize run under the global claim; disk unlinks run lock-free.</summary>
    internal const int DeleteBatchSize = 50;

    /// <summary>How long after its mark a file that is still there was left by a deletion that stopped.</summary>
    internal static readonly TimeSpan StoppedDeletionAge = TimeSpan.FromHours(1);

    private static readonly UpgradeRequestStatus[] ActiveUpgrades =
    [
        UpgradeRequestStatus.Queued, UpgradeRequestStatus.Searching,
        UpgradeRequestStatus.Downloading, UpgradeRequestStatus.AwaitingIngest,
    ];

    // used_paths has to know every way of playing a file that PurgeForSongsAsync knows. Assets and videos are
    // stored with forward slashes and songs with the system's own, so its paths are compared with forward ones.
    // "copy" is the content-store file of an asset registered somewhere else (StoredTrackReuse makes one).
    // waiting: a finished download with no song row at its path. A removed song's row counts as one, unless
    // the library owner downloaded the same bytes again after the removal: the scan is about to revive that
    // row. A member's download never waits for a scan.
    // @checking: assets a deletion has already marked and checks again. A video needs no such exception, as it
    // keeps its path until its file is gone.
    private const string UnusedSql = """
        WITH live AS (
            SELECT "Id", "SourcePath", "DestinationPath", "PreviousDestinationPath", "AudioAssetId", "SourceReleasedAtUtc"
            FROM "Songs" WHERE "DeletedAtUtc" IS NULL
        ),
        waiting AS (
            SELECT w."DownloadedFilePath" AS path, w."DownloadedVideoFilePath" AS video
            FROM "WishlistItems" w
            LEFT JOIN "AudioAssets" a ON a."StoragePath" = w."DownloadedFilePath"
            WHERE w."Status" = @downloading
               OR (w."Status" = @downloaded AND w."DownloadedFilePath" IS NOT NULL AND NOT EXISTS (
                   SELECT 1 FROM "Songs" s
                   WHERE s."OwnerUserId" = w."OwnerUserId"
                     AND replace(s."SourcePath", '\', '/') = w."DownloadedFilePath"
                     AND (s."DeletedAtUtc" IS NULL OR w."OwnerUserId" <> @libraryOwner OR a."Id" IS NULL
                          OR s."DeletedAtUtc" >= a."LastReferencedAtUtc")))
        ),
        used AS (
            SELECT "SourcePath" AS path FROM live
            UNION ALL SELECT "DestinationPath" FROM live WHERE "DestinationPath" IS NOT NULL
            UNION ALL SELECT "PreviousDestinationPath" FROM live
                WHERE "SourceReleasedAtUtc" IS NOT NULL AND "PreviousDestinationPath" IS NOT NULL
            UNION ALL SELECT a."StoragePath" FROM "AudioAssets" a JOIN live s ON s."AudioAssetId" = a."Id"
            UNION ALL SELECT path FROM waiting WHERE path IS NOT NULL
            UNION ALL SELECT "DownloadedFilePath" FROM "UpgradeRequests"
                WHERE "DownloadedFilePath" IS NOT NULL AND "Status" = ANY(@upgrading)
        ),
        used_paths AS (
            SELECT replace(path, '\', '/') AS path FROM used
        ),
        assets AS (
            SELECT "Id" AS id, "StoragePath" AS path, "SizeBytes" AS size, "LastReferencedAtUtc" AS used_at,
                CASE WHEN @store <> '' THEN
                    @store || substr("Sha256", 1, 2) || '/' || substr("Sha256", 3, 2) || '/' || "Sha256"
                    || CASE WHEN "Container" = '' THEN '' ELSE '.' || "Container" END
                END AS copy
            FROM "AudioAssets" WHERE "PurgedAtUtc" IS NULL OR "Id" = ANY(@checking)
        ),
        unused_audio AS (
            SELECT * FROM assets f
            WHERE EXISTS (SELECT 1 FROM unnest(@roots) r WHERE starts_with(f.path, r))
              AND NOT EXISTS (SELECT 1 FROM unnest(@protected) p WHERE starts_with(f.path, p))
              AND NOT EXISTS (SELECT 1 FROM used_paths u WHERE u.path = f.path)
              AND NOT EXISTS (SELECT 1 FROM used_paths u WHERE u.path = f.copy)
        ),
        unused_video AS (
            SELECT v."Id" AS id, v."FilePath" AS path, COALESCE(v."FileSizeBytes", 0) AS size,
                v."FetchedAtUtc" AS used_at, v."SongId" AS song_id
            FROM "SongMusicVideos" v
            WHERE v."FilePath" IS NOT NULL
              AND EXISTS (SELECT 1 FROM unnest(@roots) r WHERE starts_with(v."FilePath", r))
              AND NOT EXISTS (SELECT 1 FROM unnest(@protected) p WHERE starts_with(v."FilePath", p))
              AND NOT EXISTS (
                  SELECT 1 FROM "SongMusicVideos" o LEFT JOIN live s ON s."Id" = o."SongId"
                  WHERE o."FilePath" = v."FilePath" AND (s."Id" IS NOT NULL OR o."Status" = @fetching))
              AND NOT EXISTS (SELECT 1 FROM waiting w WHERE w.video = v."FilePath")
              AND NOT EXISTS (
                  SELECT 1 FROM "WishlistItems" w JOIN live s ON s."Id" = w."DownloadedSongId"
                  WHERE w."DownloadedVideoFilePath" = v."FilePath" AND w."Status" = @downloaded)
        ),
        -- Removed songs can share one video file: one row for it.
        listed_video AS (
            SELECT DISTINCT ON (path) id, path, size FROM unused_video ORDER BY path, id
        )
        """;

    // had: every song row, removed ones too, that had an unused audio file.
    private const string PageSql = UnusedSql + """
        ,
        had AS (
            SELECT f.id, s."Id" AS song_id FROM unused_audio f JOIN "Songs" s ON s."AudioAssetId" = f.id
            UNION SELECT f.id, s."Id" FROM unused_audio f JOIN "Songs" s ON s."SourcePath" = f.path
            UNION SELECT f.id, s."Id" FROM unused_audio f JOIN "Songs" s ON s."SourcePath" = f.copy
            UNION SELECT f.id, s."Id" FROM unused_audio f JOIN "Songs" s ON s."DestinationPath" = f.path
        ),
        files AS (
            SELECT 0 AS kind, f.id, f.path, f.size,
                GREATEST(f.used_at, MAX(s."LastPlayedAtUtc"), MAX(p."LastPlayedAtUtc")) AS last_used
            FROM unused_audio f
            LEFT JOIN had h ON h.id = f.id
            LEFT JOIN "Songs" s ON s."Id" = h.song_id
            LEFT JOIN "UserSongStates" p ON p."SongId" = h.song_id
            GROUP BY f.id, f.path, f.size, f.used_at
            UNION ALL
            SELECT 1, l.id, l.path, l.size,
                GREATEST(MAX(v.used_at), MAX(s."LastPlayedAtUtc"), MAX(p."LastPlayedAtUtc"))
            FROM listed_video l
            JOIN unused_video v ON v.path = l.path
            JOIN "Songs" s ON s."Id" = v.song_id
            LEFT JOIN "UserSongStates" p ON p."SongId" = v.song_id
            GROUP BY l.id, l.path, l.size
        ),
        totals AS (
            SELECT COUNT(*)::int AS total_count, COALESCE(SUM(size), 0)::bigint AS total_bytes
            FROM (SELECT size FROM unused_audio UNION ALL SELECT size FROM listed_video) sizes
        ),
        page AS (
            SELECT * FROM files ORDER BY {order} LIMIT @take OFFSET @skip
        )
        SELECT totals.total_count AS "Total", totals.total_bytes AS "TotalBytes",
            page.kind AS "Kind", page.id AS "Id", page.path AS "Path", page.size AS "SizeBytes",
            page.last_used AS "LastUsedAtUtc", last."Title", last."Artist", last."Owner" AS "LastOwner"
        FROM totals
        LEFT JOIN page ON TRUE
        LEFT JOIN LATERAL (
            SELECT s."Title", s."Artist", COALESCE(u."DisplayName", u."Email") AS "Owner"
            FROM (
                SELECT h.song_id FROM had h WHERE page.kind = 0 AND h.id = page.id
                UNION ALL SELECT v.song_id FROM unused_video v WHERE page.kind = 1 AND v.path = page.path
            ) ids
            JOIN "Songs" s ON s."Id" = ids.song_id
            LEFT JOIN "Users" u ON u."Id" = s."OwnerUserId"
            ORDER BY s."DeletedAtUtc" DESC NULLS LAST, s."Id" DESC
            LIMIT 1
        ) last ON page.id IS NOT NULL
        ORDER BY {order}
        """;

    private const string StillUnusedSql = UnusedSql + """

        SELECT 0 AS "Kind", id AS "Id" FROM unused_audio WHERE id = ANY(@checking)
        UNION ALL SELECT 1, id FROM unused_video WHERE id = ANY(@videos)
        """;

    private sealed class RefRow
    {
        public int Kind { get; set; }
        public int Id { get; set; }
    }

    private sealed class PageRow
    {
        public int Total { get; set; }
        public long TotalBytes { get; set; }
        public int? Kind { get; set; }
        public int? Id { get; set; }
        public string? Path { get; set; }
        public long? SizeBytes { get; set; }
        public DateTime? LastUsedAtUtc { get; set; }
        public string? Title { get; set; }
        public string? Artist { get; set; }
        public string? LastOwner { get; set; }
    }

    public async Task<UnusedFilesPage> ListAsync(
        UnusedFileSort sort, bool descending, int skip, int take, CancellationToken ct)
    {
        await MeasureVideosAsync(ct);
        await UnmarkUndeletedAsync(ct);

        var direction = descending ? "DESC" : "ASC";
        var column = sort == UnusedFileSort.Size ? "size" : "last_used";
        var sql = PageSql.Replace("{order}", $"{column} {direction}, kind, id", StringComparison.Ordinal);
        var rows = await db.Database
            .SqlQueryRaw<PageRow>(sql, [.. Parameters(), new NpgsqlParameter("skip", skip), new NpgsqlParameter("take", take)])
            .ToListAsync(ct);

        var total = rows.Count > 0 ? rows[0].Total : 0;
        var totalBytes = rows.Count > 0 ? rows[0].TotalBytes : 0L;
        return new UnusedFilesPage(
            [.. rows
                .Where(r => r.Id.HasValue)
                .Select(r => new UnusedFile(
                    (UnusedFileKind)r.Kind!.Value, r.Id!.Value, r.Title, r.Artist, Path.GetFileName(r.Path!),
                    r.SizeBytes!.Value, r.LastUsedAtUtc!.Value, r.LastOwner))],
            total,
            totalBytes);
    }

    private object[] Parameters(params int[] checking)
    {
        var roots = DeletableRoots.From(options.CurrentValue, syncOptions.CurrentValue);
        var store = options.CurrentValue.ResolvedContentStoreDirectory;
        return
        [
            new NpgsqlParameter("roots", roots.Roots),
            new NpgsqlParameter("protected", roots.Protected),
            new NpgsqlParameter("store", string.IsNullOrWhiteSpace(store) ? "" : IndexService.NormalizeRootPrefix(store)),
            new NpgsqlParameter("downloading", (int)WishlistItemStatus.Downloading),
            new NpgsqlParameter("downloaded", (int)WishlistItemStatus.Downloaded),
            new NpgsqlParameter<int>("fetching", (int)MusicVideoStatus.Fetching),
            new NpgsqlParameter("libraryOwner", WellKnownUsers.OwnerId),
            new NpgsqlParameter("checking", checking),
            new NpgsqlParameter("upgrading", ActiveUpgrades.Select(s => (int)s).ToArray()),
        ];
    }

    /// <summary>
    /// A video row carries no size until its song is removed, and the listing sorts and totals by size in
    /// SQL, so the missing ones are read from disk first.
    /// </summary>
    private async Task MeasureVideosAsync(CancellationToken ct)
    {
        var unmeasured = await db.SongMusicVideos
            .IgnoreQueryFilters()
            .Where(v => v.FilePath != null && v.FileSizeBytes == null && v.Status != MusicVideoStatus.Fetching
                && v.Song.DeletedAtUtc != null)
            .ToListAsync(ct);
        foreach (var video in unmeasured)
        {
            try
            {
                video.FileSizeBytes = fileSystem.FileInfo.New(video.FilePath!).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                video.FileSizeBytes = 0;
            }
        }
        if (unmeasured.Count > 0)
            await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Takes the purge mark off audio files that are still there, so they are listed again: a deletion that
    /// stopped between its marks and its deletes, or whose delete failed, left them on disk.
    /// </summary>
    private async Task UnmarkUndeletedAsync(CancellationToken ct)
    {
        // The claim below does not reach another process, and during a deploy two run: a deletion there may
        // have marked its files and not deleted them yet.
        var before = time.GetUtcNow().UtcDateTime - StoppedDeletionAge;
        var roots = DeletableRoots.From(options.CurrentValue, syncOptions.CurrentValue);
        var unconfirmed = await db.AudioAssets
            .AsNoTracking()
            .Where(a => a.PurgedAtUtc != null && a.PurgedAtUtc < before && a.PurgeConfirmedAtUtc == null)
            .ToListAsync(ct);
        var allowed = unconfirmed.Where(a => roots.Allows(a.StoragePath)).ToList();
        if (allowed.Count == 0)
            return;

        var leftIds = new HashSet<int>();
        var goneIds = new HashSet<int>();
        foreach (var asset in allowed)
        {
            if (IsOnDisk(asset))
                leftIds.Add(asset.Id);
            else
                goneIds.Add(asset.Id);
        }

        // A deletion holds either the claim or a per-path deletion reservation from its marks to its finalize.
        using var claim = await AudioAssetRegistry.ClaimAsync(ct);
        var ids = leftIds.Concat(goneIds).ToList();
        var assets = await db.AudioAssets
            .Where(a => ids.Contains(a.Id) && a.PurgedAtUtc != null && a.PurgedAtUtc < before && a.PurgeConfirmedAtUtc == null)
            .ToListAsync(ct);
        if (assets.Count == 0)
            return;

        var now = time.GetUtcNow().UtcDateTime;
        foreach (var asset in assets.Where(a => !PathsOf(a).Any(AudioAssetRegistry.IsDeleteReserved)))
        {
            if (leftIds.Contains(asset.Id) && IsOnDisk(asset))
            {
                asset.PurgedAtUtc = null;
                asset.PurgeConfirmedAtUtc = null;
            }
            else
            {
                asset.PurgeConfirmedAtUtc = now;
            }
        }
        await db.SaveChangesAsync(ct);
    }

    // By size too: somebody may have put another file at the path since.
    private bool IsOnDisk(AudioAsset asset) => PathsOf(asset).Any(path =>
    {
        try
        {
            var file = fileSystem.FileInfo.New(path);
            return file.Exists && file.Length == asset.SizeBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    });

    private sealed class Tally
    {
        public int Deleted;
        public long Bytes;
        public int InUse;
        public int Failed;
    }

    /// <summary>A file to delete, with every row that names it and all it has on disk.</summary>
    private sealed record Candidate((UnusedFileKind Kind, int Id) File, string[] Paths, AudioAsset[] Assets, SongMusicVideo[] Videos)
    {
        public void Mark(DateTime? purgedAtUtc)
        {
            foreach (var asset in Assets)
            {
                asset.PurgedAtUtc = purgedAtUtc;
                asset.PurgeConfirmedAtUtc = null;
            }
            foreach (var video in Videos)
                video.PurgedAtUtc = purgedAtUtc;
        }
    }

    /// <summary>
    /// Deletes the files that are still unused. Each batch runs in three phases so slow disk unlinks never
    /// stall unrelated writers behind <see cref="AudioAssetRegistry.ClaimAsync"/>:
    /// <list type="number">
    /// <item>Under <see cref="AudioAssetRegistry.ClaimAsync"/>: check candidates, save purge marks, check
    /// again (for rolling-deploy safety where a second process does not share the in-process claim), revert
    /// any candidate that became in use, and reserve the surviving paths via
    /// <see cref="AudioAssetRegistry.ReserveDeletePaths"/> before releasing the claim.</item>
    /// <item>Outside <see cref="AudioAssetRegistry.ClaimAsync"/> (while holding the per-path reservation):
    /// unlink the files on disk with <see cref="TryDelete"/>.</item>
    /// <item>Under <see cref="AudioAssetRegistry.ClaimAsync"/> (still holding the per-path reservation):
    /// clear purge marks on failed deletes, finalize succeeded rows, and save with
    /// <see cref="CancellationToken.None"/>; only then release the per-path reservation.</item>
    /// </list>
    /// <para>
    /// What remains: another process that starts to use a file after the second check, while this batch is
    /// being deleted, and that looked at the file or its mark before then, ends up with a row without a file.
    /// A run that dies between the marks and the deletes leaves files on disk, which the next listing shows again
    /// (<see cref="UnmarkUndeletedAsync"/>).
    /// </para>
    /// </summary>
    public async Task<UnusedFileDeletion> DeleteAsync(IReadOnlyCollection<UnusedFileRef> files, CancellationToken ct)
    {
        var tally = new Tally();
        var roots = DeletableRoots.From(options.CurrentValue, syncOptions.CurrentValue);
        foreach (var batch in files.Distinct().Chunk(DeleteBatchSize))
        {
            // Phase 1: Claim-and-mark under the global asset claim, then reserve surviving paths before releasing.
            List<Candidate> toDelete;
            DateTime now;
            IDisposable deleteReservation;
            using (await AudioAssetRegistry.ClaimAsync(ct))
            {
                db.ChangeTracker.Clear();
                var (candidates, replaced) = await CandidatesAsync(batch, ct);
                tally.Failed += replaced;
                tally.Failed += candidates.RemoveAll(c => !c.Paths.All(roots.Allows));
                var unused = await StillUnusedAsync(candidates, ct);
                tally.InUse += candidates.RemoveAll(c => !unused.Contains(c.File));

                if (candidates.Count == 0)
                    continue;

                now = time.GetUtcNow().UtcDateTime;
                foreach (var candidate in candidates)
                    candidate.Mark(now);
                await db.SaveChangesAsync(ct);

                // Not the request's token from here: the marks have to end as true or be taken back.
                unused = await StillUnusedAsync(candidates, CancellationToken.None);
                toDelete = new List<Candidate>(candidates.Count);
                var revertedInUse = false;
                foreach (var candidate in candidates)
                {
                    if (!unused.Contains(candidate.File))
                    {
                        candidate.Mark(null);
                        tally.InUse++;
                        revertedInUse = true;
                    }
                    else
                    {
                        toDelete.Add(candidate);
                    }
                }

                if (revertedInUse)
                    await db.SaveChangesAsync(CancellationToken.None);

                if (toDelete.Count == 0)
                    continue;

                deleteReservation = AudioAssetRegistry.ReserveDeletePaths(toDelete.SelectMany(c => c.Paths));
            }

            // Phase 2 & 3: Hold the per-path deletion reservation across lock-free disk unlinks and the
            // short finalize commit under ClaimAsync so no concurrent writer revives or overwrites an
            // in-flight path before TryDelete and the final save finish.
            using (deleteReservation)
            {
                var results = new List<(Candidate Candidate, bool Deleted, long Bytes)>(toDelete.Count);
                foreach (var candidate in toDelete)
                {
                    var deleted = TryDelete(candidate.Paths, out var bytes);
                    results.Add((candidate, deleted, bytes));
                }

                using (await AudioAssetRegistry.ClaimAsync(CancellationToken.None))
                {
                    foreach (var (candidate, deleted, bytes) in results)
                    {
                        if (!deleted)
                        {
                            candidate.Mark(null);
                            tally.Failed++;
                        }
                        else
                        {
                            foreach (var asset in candidate.Assets)
                            {
                                asset.PurgeConfirmedAtUtc = now;
                                AudioAssetRegistry.UnmarkLeft(asset, asset.StoragePath);
                            }
                            foreach (var video in candidate.Videos)
                                video.MarkPurged(now);
                            tally.Deleted++;
                            tally.Bytes += bytes;
                        }
                    }
                    await db.SaveChangesAsync(CancellationToken.None);
                }
            }
        }
        db.ChangeTracker.Clear();
        logger.LogInformation(
            "Deleted {Deleted} unused files ({Bytes} bytes); {InUse} in use again, {Failed} failed",
            tally.Deleted, tally.Bytes, tally.InUse, tally.Failed);
        return new UnusedFileDeletion(tally.Deleted, tally.Bytes, tally.InUse, tally.Failed);
    }

    /// <returns>The files, and how many of <paramref name="batch"/> are videos whose row holds another clip now.</returns>
    private async Task<(List<Candidate> Candidates, int Replaced)> CandidatesAsync(UnusedFileRef[] batch, CancellationToken ct)
    {
        var audioIds = batch.Where(f => f.Kind == UnusedFileKind.Audio).Select(f => f.Id).ToList();
        var chosen = batch.Where(f => f.Kind == UnusedFileKind.Video).ToList();
        var videoIds = chosen.Select(f => f.Id).ToList();
        // With every other row at the same path: the file goes for all of them.
        var assets = await db.AudioAssets
            .Where(a => a.PurgedAtUtc == null
                && db.AudioAssets.Any(o => audioIds.Contains(o.Id) && o.PurgedAtUtc == null && o.StoragePath == a.StoragePath))
            .ToListAsync(ct);
        var videos = await db.SongMusicVideos
            .IgnoreQueryFilters()
            .Where(v => v.FilePath != null
                && db.SongMusicVideos.IgnoreQueryFilters().Any(o => videoIds.Contains(o.Id) && o.FilePath == v.FilePath))
            .ToListAsync(ct);

        var names = videos.ToDictionary(v => v.Id, v => Path.GetFileName(v.FilePath));
        var replaced = chosen.RemoveAll(f => names.TryGetValue(f.Id, out var name) && name != f.FileName);
        var current = chosen.Select(f => f.Id).ToHashSet();

        return (
        [
            .. assets.Where(a => audioIds.Contains(a.Id)).Select(a => new Candidate(
                (UnusedFileKind.Audio, a.Id), PathsOf(a), [.. assets.Where(o => o.StoragePath == a.StoragePath)], [])),
            .. videos.Where(v => current.Contains(v.Id)).DistinctBy(v => v.FilePath).Select(v => new Candidate(
                (UnusedFileKind.Video, v.Id), [v.FilePath!, Path.ChangeExtension(v.FilePath!, ".jpg")],
                [], [.. videos.Where(o => o.FilePath == v.FilePath)])),
        ], replaced);
    }

    private async Task<HashSet<(UnusedFileKind Kind, int Id)>> StillUnusedAsync(List<Candidate> candidates, CancellationToken ct)
    {
        if (candidates.Count == 0)
            return [];
        var rows = await db.Database
            .SqlQueryRaw<RefRow>(StillUnusedSql,
                [.. Parameters(Ids(UnusedFileKind.Audio)), new NpgsqlParameter("videos", Ids(UnusedFileKind.Video))])
            .ToListAsync(ct);
        return [.. rows.Select(r => ((UnusedFileKind)r.Kind, r.Id))];

        int[] Ids(UnusedFileKind kind) => [.. candidates.Where(c => c.File.Kind == kind).Select(c => c.File.Id)];
    }

    /// <summary>The content-store copy first, when the asset is registered elsewhere, then the asset's own file.</summary>
    private string[] PathsOf(AudioAsset asset)
    {
        if (string.IsNullOrWhiteSpace(options.CurrentValue.ResolvedContentStoreDirectory))
            return [asset.StoragePath];
        var copy = registry.ContentPath(asset.Sha256, asset.Container);
        return copy == asset.StoragePath ? [asset.StoragePath] : [copy, asset.StoragePath];
    }

    /// <summary>Deletes in order and stops at the first failure. A file already gone is not one.</summary>
    private bool TryDelete(IEnumerable<string> paths, out long bytes)
    {
        bytes = 0;
        foreach (var path in paths)
        {
            try
            {
                var file = fileSystem.FileInfo.New(path);
                if (!file.Exists)
                    continue;
                var length = file.Length;
                file.Delete();
                bytes += length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not delete unused file {Path}", LogSanitizer.ForLog(path));
                return false;
            }
        }
        return true;
    }
}
