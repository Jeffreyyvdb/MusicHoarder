using System.IO.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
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

public readonly record struct UnusedFileRef(UnusedFileKind Kind, int Id);

/// <summary>
/// What a deletion did. <paramref name="InUse"/> counts files something started to use since they were
/// listed; <paramref name="Failed"/> those that could not be deleted. Both stay.
/// </summary>
public sealed record UnusedFileDeletion(int Deleted, long DeletedBytes, int InUse, int Failed);

/// <summary>
/// The stored audio files (<see cref="AudioAsset"/>) and music video files (<see cref="SongMusicVideo"/>)
/// that no live library row uses, and their deletion. Nothing calls the deletion on its own: files are
/// kept until an admin picks them.
/// <para>
/// A file is used while a live song plays it in any of the ways
/// <see cref="AudioAssetRegistry.PurgeForSongsAsync"/> knows, or while a download or upgrade that fetched
/// it has not become a song yet.
/// </para>
/// </summary>
public sealed class UnusedFiles(
    MusicHoarderDbContext db,
    AudioAssetRegistry registry,
    IFileSystem fileSystem,
    IOptions<MusicEnricherOptions> options,
    IOptionsMonitor<SyncOptions> syncOptions,
    TimeProvider time,
    ILogger<UnusedFiles> logger)
{
    /// <summary>Files per claim: every link and download waits while one batch is checked and deleted.</summary>
    internal const int DeleteBatchSize = 50;

    private static readonly UpgradeRequestStatus[] ActiveUpgrades =
    [
        UpgradeRequestStatus.Queued, UpgradeRequestStatus.Searching,
        UpgradeRequestStatus.Downloading, UpgradeRequestStatus.AwaitingIngest,
    ];

    // used_paths is the listing's form of PurgeForSongsAsync and of ClaimedPathsAsync: change them together.
    // "copy" is the content-store file of an asset registered somewhere else (StoredTrackReuse makes one).
    private const string UnusedSql = """
        WITH live AS (
            SELECT "Id", "SourcePath", "DestinationPath", "PreviousDestinationPath", "AudioAssetId", "SourceReleasedAtUtc"
            FROM "Songs" WHERE "DeletedAtUtc" IS NULL
        ),
        used_paths AS (
            SELECT "SourcePath" AS path FROM live
            UNION ALL SELECT "DestinationPath" FROM live WHERE "DestinationPath" IS NOT NULL
            UNION ALL SELECT "PreviousDestinationPath" FROM live
                WHERE "SourceReleasedAtUtc" IS NOT NULL AND "PreviousDestinationPath" IS NOT NULL
            UNION ALL SELECT a."StoragePath" FROM "AudioAssets" a JOIN live s ON s."AudioAssetId" = a."Id"
            UNION ALL SELECT "DownloadedFilePath" FROM "WishlistItems"
                WHERE "DownloadedFilePath" IS NOT NULL
                  AND ("Status" = @downloading OR ("Status" = @downloaded AND "DownloadedSongId" IS NULL))
            UNION ALL SELECT "DownloadedFilePath" FROM "UpgradeRequests"
                WHERE "DownloadedFilePath" IS NOT NULL AND "Status" = ANY(@upgrading)
        ),
        assets AS (
            SELECT "Id" AS id, "StoragePath" AS path, "SizeBytes" AS size, "LastReferencedAtUtc" AS used_at,
                CASE WHEN @store <> '' THEN
                    @store || substr("Sha256", 1, 2) || '/' || substr("Sha256", 3, 2) || '/' || "Sha256"
                    || CASE WHEN "Container" = '' THEN '' ELSE '.' || "Container" END
                END AS copy
            FROM "AudioAssets" WHERE "PurgedAtUtc" IS NULL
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
            WHERE v."PurgedAtUtc" IS NULL AND v."FilePath" IS NOT NULL
              AND EXISTS (SELECT 1 FROM unnest(@roots) r WHERE starts_with(v."FilePath", r))
              AND NOT EXISTS (SELECT 1 FROM unnest(@protected) p WHERE starts_with(v."FilePath", p))
              AND NOT EXISTS (
                  SELECT 1 FROM "SongMusicVideos" o JOIN live s ON s."Id" = o."SongId" WHERE o."FilePath" = v."FilePath")
              AND NOT EXISTS (
                  SELECT 1 FROM "WishlistItems" w
                  WHERE w."DownloadedVideoFilePath" = v."FilePath" AND w."Status" IN (@downloading, @downloaded)
                    AND (w."DownloadedSongId" IS NULL OR w."DownloadedSongId" IN (SELECT "Id" FROM live)))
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
            SELECT 1, v.id, v.path, v.size,
                GREATEST(v.used_at, MAX(s."LastPlayedAtUtc"), MAX(p."LastPlayedAtUtc"))
            FROM unused_video v
            JOIN "Songs" s ON s."Id" = v.song_id
            LEFT JOIN "UserSongStates" p ON p."SongId" = v.song_id
            GROUP BY v.id, v.path, v.size, v.used_at
        ),
        page AS (
            SELECT * FROM files ORDER BY {order} LIMIT @take OFFSET @skip
        )
        SELECT page.kind AS "Kind", page.id AS "Id", page.path AS "Path", page.size AS "SizeBytes",
            page.last_used AS "LastUsedAtUtc", last."Title", last."Artist", last."Owner" AS "LastOwner"
        FROM page
        LEFT JOIN LATERAL (
            SELECT s."Title", s."Artist", COALESCE(u."DisplayName", u."Email") AS "Owner"
            FROM (
                SELECT h.song_id FROM had h WHERE page.kind = 0 AND h.id = page.id
                UNION ALL SELECT v.song_id FROM unused_video v WHERE page.kind = 1 AND v.id = page.id
            ) ids
            JOIN "Songs" s ON s."Id" = ids.song_id
            LEFT JOIN "Users" u ON u."Id" = s."OwnerUserId"
            ORDER BY s."DeletedAtUtc" DESC NULLS LAST, s."Id" DESC
            LIMIT 1
        ) last ON TRUE
        ORDER BY {order}
        """;

    private const string TotalsSql = UnusedSql + """

        SELECT COUNT(*)::int AS "Count", COALESCE(SUM(size), 0)::bigint AS "Bytes"
        FROM (SELECT size FROM unused_audio UNION ALL SELECT size FROM unused_video) sizes
        """;

    private sealed class PageRow
    {
        public int Kind { get; set; }
        public int Id { get; set; }
        public string Path { get; set; } = "";
        public long SizeBytes { get; set; }
        public DateTime LastUsedAtUtc { get; set; }
        public string? Title { get; set; }
        public string? Artist { get; set; }
        public string? LastOwner { get; set; }
    }

    private sealed class TotalsRow
    {
        public int Count { get; set; }
        public long Bytes { get; set; }
    }

    public async Task<UnusedFilesPage> ListAsync(
        UnusedFileSort sort, bool descending, int skip, int take, CancellationToken ct)
    {
        await MeasureVideosAsync(ct);

        var direction = descending ? "DESC" : "ASC";
        var column = sort == UnusedFileSort.Size ? "size" : "last_used";
        var sql = PageSql.Replace("{order}", $"{column} {direction}, kind, id", StringComparison.Ordinal);
        var rows = await db.Database
            .SqlQueryRaw<PageRow>(sql, [.. Parameters(), new NpgsqlParameter("skip", skip), new NpgsqlParameter("take", take)])
            .ToListAsync(ct);
        var totals = (await db.Database.SqlQueryRaw<TotalsRow>(TotalsSql, Parameters()).ToListAsync(ct))[0];

        return new UnusedFilesPage(
            [.. rows.Select(r => new UnusedFile(
                (UnusedFileKind)r.Kind, r.Id, r.Title, r.Artist, Path.GetFileName(r.Path),
                r.SizeBytes, r.LastUsedAtUtc, r.LastOwner))],
            totals.Count,
            totals.Bytes);
    }

    private object[] Parameters()
    {
        var roots = DeletableRoots.From(options.Value, syncOptions.CurrentValue);
        var store = options.Value.ResolvedContentStoreDirectory;
        return
        [
            new NpgsqlParameter("roots", roots.Roots),
            new NpgsqlParameter("protected", roots.Protected),
            new NpgsqlParameter("store", string.IsNullOrWhiteSpace(store) ? "" : IndexService.NormalizeRootPrefix(store)),
            new NpgsqlParameter("downloading", (int)WishlistItemStatus.Downloading),
            new NpgsqlParameter("downloaded", (int)WishlistItemStatus.Downloaded),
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
            .Where(v => v.PurgedAtUtc == null && v.FilePath != null && v.FileSizeBytes == null
                && v.Song.DeletedAtUtc != null)
            .ToListAsync(ct);
        foreach (var video in unmeasured)
        {
            var file = fileSystem.FileInfo.New(video.FilePath!);
            video.FileSizeBytes = file.Exists ? file.Length : 0;
        }
        if (unmeasured.Count > 0)
            await db.SaveChangesAsync(ct);
    }

    private sealed class Tally
    {
        public int Deleted;
        public long Bytes;
        public int InUse;
        public int Failed;
    }

    /// <summary>
    /// Deletes the files that are still unused. Each batch is checked and deleted under
    /// <see cref="AudioAssetRegistry.ClaimAsync"/>, held until the purge marks are saved, so nothing can
    /// start using a file in between. The file goes first and its row is marked after: a delete that fails,
    /// or a run that stops midway, leaves an unmarked row (with or without its file) that is listed again,
    /// and never a file no row accounts for, which a scan would make a song of.
    /// </summary>
    public async Task<UnusedFileDeletion> DeleteAsync(IReadOnlyCollection<UnusedFileRef> files, CancellationToken ct)
    {
        var tally = new Tally();
        var roots = DeletableRoots.From(options.Value, syncOptions.CurrentValue);
        foreach (var batch in files.Distinct().Chunk(DeleteBatchSize))
        {
            using var claim = await AudioAssetRegistry.ClaimAsync(ct);
            db.ChangeTracker.Clear();
            await DeleteAudioAsync(Ids(batch, UnusedFileKind.Audio), roots, tally, ct);
            await DeleteVideosAsync(Ids(batch, UnusedFileKind.Video), roots, tally, ct);
            // Not the request's token: the files are gone, so the marks are saved even if the caller left.
            await db.SaveChangesAsync(CancellationToken.None);
        }
        db.ChangeTracker.Clear();
        logger.LogInformation(
            "Deleted {Deleted} unused files ({Bytes} bytes); {InUse} in use again, {Failed} failed",
            tally.Deleted, tally.Bytes, tally.InUse, tally.Failed);
        return new UnusedFileDeletion(tally.Deleted, tally.Bytes, tally.InUse, tally.Failed);

        static List<int> Ids(IEnumerable<UnusedFileRef> batch, UnusedFileKind kind) =>
            [.. batch.Where(f => f.Kind == kind).Select(f => f.Id)];
    }

    private async Task DeleteAudioAsync(List<int> ids, DeletableRoots roots, Tally tally, CancellationToken ct)
    {
        if (ids.Count == 0)
            return;

        var assets = await db.AudioAssets.Where(a => a.PurgedAtUtc == null && ids.Contains(a.Id)).ToListAsync(ct);
        var candidates = new List<(AudioAsset Asset, string[] Paths)>();
        foreach (var asset in assets)
        {
            var paths = PathsOf(asset);
            if (paths.All(roots.Allows))
                candidates.Add((asset, paths));
            else
                tally.Failed++;
        }

        var claimed = await ClaimedPathsAsync(candidates.SelectMany(c => c.Paths).ToList(), ct);
        tally.InUse += candidates.RemoveAll(c => c.Paths.Any(claimed.Contains));
        var played = await registry.PurgeForSongsAsync(
            db, candidates.SelectMany(c => c.Paths).ToList(), new HashSet<int>(), ct);

        foreach (var (asset, paths) in candidates)
        {
            if (paths.Any(played.Contains))
            {
                Keep(asset.StoragePath);
                tally.InUse++;
            }
            else if (TryDelete(paths, out var bytes))
            {
                tally.Deleted++;
                tally.Bytes += bytes;
            }
            else
            {
                Keep(asset.StoragePath);
                tally.Failed++;
            }
        }

        // Drops the purge marks PurgeForSongsAsync put on the assets at a path that stays.
        void Keep(string storagePath)
        {
            foreach (var entry in db.ChangeTracker.Entries<AudioAsset>().Where(e => e.Entity.StoragePath == storagePath))
                entry.State = EntityState.Unchanged;
        }
    }

    /// <summary>The content-store copy first, when the asset is registered elsewhere, then the asset's own file.</summary>
    private string[] PathsOf(AudioAsset asset)
    {
        if (string.IsNullOrWhiteSpace(options.Value.ResolvedContentStoreDirectory))
            return [asset.StoragePath];
        var copy = registry.ContentPath(asset.Sha256, asset.Container);
        return copy == asset.StoragePath ? [asset.StoragePath] : [copy, asset.StoragePath];
    }

    private async Task<HashSet<string>> ClaimedPathsAsync(List<string> paths, CancellationToken ct)
    {
        var downloads = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.DownloadedFilePath != null && paths.Contains(w.DownloadedFilePath)
                && (w.Status == WishlistItemStatus.Downloading
                    || (w.Status == WishlistItemStatus.Downloaded && w.DownloadedSongId == null)))
            .Select(w => w.DownloadedFilePath!)
            .ToListAsync(ct);
        var upgrades = await db.UpgradeRequests
            .IgnoreQueryFilters()
            .Where(u => u.DownloadedFilePath != null && paths.Contains(u.DownloadedFilePath)
                && ActiveUpgrades.Contains(u.Status))
            .Select(u => u.DownloadedFilePath!)
            .ToListAsync(ct);
        return downloads.Concat(upgrades).ToHashSet(StringComparer.Ordinal);
    }

    private async Task DeleteVideosAsync(List<int> ids, DeletableRoots roots, Tally tally, CancellationToken ct)
    {
        if (ids.Count == 0)
            return;

        var selected = await db.SongMusicVideos
            .IgnoreQueryFilters()
            .Where(v => ids.Contains(v.Id) && v.PurgedAtUtc == null && v.FilePath != null)
            .Select(v => v.FilePath!)
            .ToListAsync(ct);
        var paths = selected.Distinct().ToList();
        var rows = await db.SongMusicVideos
            .IgnoreQueryFilters()
            .Include(v => v.Song)
            .Where(v => v.FilePath != null && paths.Contains(v.FilePath))
            .ToListAsync(ct);
        var wanted = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.DownloadedVideoFilePath != null && paths.Contains(w.DownloadedVideoFilePath)
                && (w.Status == WishlistItemStatus.Downloading || w.Status == WishlistItemStatus.Downloaded)
                && (w.DownloadedSongId == null
                    || db.Songs.IgnoreQueryFilters().Any(s => s.Id == w.DownloadedSongId && s.DeletedAtUtc == null)))
            .Select(w => w.DownloadedVideoFilePath!)
            .ToListAsync(ct);

        var now = time.GetUtcNow().UtcDateTime;
        foreach (var path in paths)
        {
            var sharing = rows.Where(v => v.FilePath == path).ToList();
            if (wanted.Contains(path) || sharing.Any(v => v.Song.DeletedAtUtc == null))
            {
                tally.InUse++;
            }
            else if (!roots.Allows(path) || !TryDelete([path], out var bytes))
            {
                tally.Failed++;
            }
            else
            {
                TryDelete([Path.ChangeExtension(path, ".jpg")], out var thumbnail);
                tally.Deleted++;
                tally.Bytes += bytes + thumbnail;
                foreach (var video in sharing)
                    video.MarkPurged(now);
            }
        }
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
