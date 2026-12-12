using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Endpoints;

public static class DashboardEndpoints
{
    public static IEndpointRouteBuilder MapDashboardEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/stats", GetStats).WithName("GetStats");
        app.MapGet("/insights", GetInsights).WithName("GetInsights");
        app.MapGet("/overview", GetOverview).WithName("GetOverview");
        app.MapGet("/library/directory-tree", GetDirectoryTree).WithName("GetDirectoryTree")
            .RequireAdmin().AllowDemoRead();
        app.MapGet("/library/directory-tree/files", GetDirectoryFiles).WithName("GetDirectoryFiles")
            .RequireAdmin().AllowDemoRead();
        app.MapPost("/library/directory-preferences", SetDirectoryPreference).WithName("SetDirectoryPreference")
            .RequireAdmin();
        return app;
    }

    private static async Task<IResult> GetDirectoryTree(
        MusicHoarderDbContext db,
        IOptions<MusicEnricherOptions> options,
        ICurrentUserAccessor currentUser)
    {
        var rows = await db.Songs
            .Where(s => s.DeletedAtUtc == null)
            .Select(s => new { s.SourcePath, s.EnrichmentStatus, s.LibraryBuildStatus, s.FileSizeBytes })
            .ToListAsync();

        // Source-relative paths the current user has tagged "expected low" (leaks/unreleased/etc.).
        var expectedLow = (await db.DirectoryPreferences
            .Where(p => p.ExpectedLow)
            .Select(p => p.Path)
            .ToListAsync())
            .ToHashSet(StringComparer.Ordinal);

        var root = BuildMatchTree(
            rows.Select(r => new MatchTreeRow(r.SourcePath, r.EnrichmentStatus, r.LibraryBuildStatus, r.FileSizeBytes)),
            SourceRootFor(currentUser.User, options.Value),
            expectedLow,
            rootLabel: currentUser.User?.IsAdmin == true ? null : "/");

        return Results.Ok(root.ToDto());
    }

    private record DirectoryPreferenceRequest(string Path, bool ExpectedLow);

    /// <summary>
    /// Upserts the current user's "expected low" flag for one source-relative folder path (the
    /// <c>Path</c> emitted by the directory tree). Setting it pulls the folder out of the work queue.
    /// </summary>
    private static async Task<IResult> SetDirectoryPreference(
        DirectoryPreferenceRequest request,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        CancellationToken ct)
    {
        if (currentUser.UserId == Guid.Empty)
            return Results.Unauthorized();

        // Normalize to the same forward-slash, no-trailing-slash form the tree node Path uses.
        var path = (request.Path ?? string.Empty).Replace('\\', '/').TrimEnd('/');

        var existing = await db.DirectoryPreferences.FirstOrDefaultAsync(p => p.Path == path, ct);
        if (existing is null)
        {
            existing = new DirectoryPreference
            {
                OwnerUserId = currentUser.UserId,
                Path = path,
            };
            db.DirectoryPreferences.Add(existing);
        }

        existing.ExpectedLow = request.ExpectedLow;
        existing.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return Results.Ok(new { path, expectedLow = existing.ExpectedLow });
    }

    /// <summary>
    /// Lists the songs that live <em>directly</em> inside a single source folder (not in nested
    /// sub-folders), so the directory-tree UI can lazily drill into a folder's actual files.
    /// </summary>
    private static async Task<IResult> GetDirectoryFiles(
        string? path,
        MusicHoarderDbContext db,
        IOptions<MusicEnricherOptions> options,
        ICurrentUserAccessor currentUser)
    {
        var prefix = EnrichmentEndpoints.ResolveFolderPrefix(
            SourceRootFor(currentUser.User, options.Value), path ?? string.Empty);
        var prefixSlash = prefix.Length == 0 ? string.Empty : prefix + "/";

        // Narrow to the folder's subtree in SQL (translatable + InMemory-test friendly, same as the
        // enrich/folder endpoint), then keep only direct children — paths whose remainder has no '/'.
        var candidates = await db.Songs
            .AsNoTracking()
            .Where(s => s.DeletedAtUtc == null)
            .Where(s => prefixSlash == "" || s.SourcePath.StartsWith(prefixSlash))
            .Select(s => new
            {
                s.Id,
                s.SourcePath,
                s.FileName,
                s.Extension,
                s.FileSizeBytes,
                s.EnrichmentStatus,
                s.LibraryBuildStatus,
                s.MatchConfidence,
                s.DestinationPath,
            })
            .ToListAsync();

        var files = candidates
            .Where(s => IsDirectChild(NormalizePath(s.SourcePath), prefix))
            .OrderBy(s => s.FileName, StringComparer.OrdinalIgnoreCase)
            .Select(s => new
            {
                s.Id,
                s.FileName,
                s.Extension,
                s.FileSizeBytes,
                EnrichmentStatus = s.EnrichmentStatus.ToString(),
                LibraryBuildStatus = s.LibraryBuildStatus.ToString(),
                s.MatchConfidence,
                s.DestinationPath,
                State = DeriveFileState(s.EnrichmentStatus, s.LibraryBuildStatus),
            })
            .ToList();

        return Results.Ok(new { Path = path ?? string.Empty, Count = files.Count, Files = files });
    }

    internal static bool IsDirectChild(string normalizedSourcePath, string prefix)
    {
        if (prefix.Length == 0)
            return !normalizedSourcePath.Contains('/');
        if (!normalizedSourcePath.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
            return false;
        var remainder = normalizedSourcePath[(prefix.Length + 1)..];
        return remainder.Length > 0 && !remainder.Contains('/');
    }

    // Collapses the two persisted status enums into the single per-file state the UI renders.
    internal static string DeriveFileState(EnrichmentStatus enrichment, LibraryBuildStatus build)
        => build == LibraryBuildStatus.Done
            ? "written"
            : enrichment switch
            {
                EnrichmentStatus.Matched => "matched",
                EnrichmentStatus.NeedsReview => "review",
                EnrichmentStatus.Failed => "failed",
                _ => "queued",
            };

    internal readonly record struct MatchTreeRow(
        string SourcePath,
        EnrichmentStatus EnrichmentStatus,
        LibraryBuildStatus LibraryBuildStatus,
        long FileSizeBytes = 0);

    /// <summary>
    /// Folds per-song enrichment/build status into a directory tree rooted at the source library,
    /// where every node's counts are rolled up from all songs anywhere beneath it.
    /// </summary>
    internal static DirectoryMatchNode BuildMatchTree(
        IEnumerable<MatchTreeRow> rows,
        string? sourceDirectory,
        IReadOnlySet<string>? expectedLowPaths = null,
        string? rootLabel = null)
    {
        var sourceRoot = NormalizePath(sourceDirectory);
        var root = new DirectoryMatchNode(
            rootLabel ?? (string.IsNullOrEmpty(sourceDirectory) ? "/" : sourceDirectory),
            string.Empty);

        foreach (var row in rows)
        {
            var node = root;
            node.Accumulate(row.EnrichmentStatus, row.LibraryBuildStatus, row.FileSizeBytes);

            var cumulative = "";
            foreach (var segment in RelativeDirectorySegments(NormalizePath(row.SourcePath), sourceRoot))
            {
                cumulative = cumulative.Length == 0 ? segment : $"{cumulative}/{segment}";
                node = node.GetOrAddChild(segment, cumulative);
                node.Accumulate(row.EnrichmentStatus, row.LibraryBuildStatus, row.FileSizeBytes);
            }

            // `node` is now the directory this file physically lives in — count it as a
            // direct file there only (not in its ancestors, which roll up cumulatively).
            node.AddDirectFile();
        }

        if (expectedLowPaths is { Count: > 0 })
            ApplyExpectedLow(root, expectedLowPaths);

        return root;
    }

    private static void ApplyExpectedLow(DirectoryMatchNode node, IReadOnlySet<string> paths)
    {
        node.ExpectedLow = paths.Contains(node.Path);
        foreach (var child in node.Children)
            ApplyExpectedLow(child, paths);
    }

    /// <summary>
    /// The folder a caller's source paths are shown relative to. The demo account's files live in
    /// their own folder, outside the library's, so its tree and its folder lookups start there.
    /// </summary>
    internal static string SourceRootFor(CurrentUser? user, MusicEnricherOptions options) =>
        user?.IsDemo == true && !string.IsNullOrWhiteSpace(options.DemoMediaDirectory)
            ? options.DemoMediaDirectory
            : options.SourceDirectory;

    private static string NormalizePath(string? path)
        => (path ?? string.Empty).Replace('\\', '/').TrimEnd('/');

    private static string[] RelativeDirectorySegments(string fullPath, string sourceRoot)
    {
        var lastSlash = fullPath.LastIndexOf('/');
        var directory = lastSlash >= 0 ? fullPath[..lastSlash] : string.Empty;
        // Only on a folder boundary: "/music-demo" starts with "/music" as a string, and stripping
        // that would show a sibling folder as "-demo/…", which gives the root away.
        if (sourceRoot.Length > 0
            && (directory.Equals(sourceRoot, StringComparison.OrdinalIgnoreCase)
                || directory.StartsWith(sourceRoot + "/", StringComparison.OrdinalIgnoreCase)))
        {
            directory = directory[sourceRoot.Length..];
        }

        return directory.Split('/', StringSplitOptions.RemoveEmptyEntries);
    }

    internal sealed class DirectoryMatchNode
    {
        private readonly Dictionary<string, DirectoryMatchNode> _children = new(StringComparer.Ordinal);

        public DirectoryMatchNode(string name, string path)
        {
            Name = name;
            Path = path;
        }

        public string Name { get; }
        public string Path { get; }
        public int Total { get; private set; }
        public int Matched { get; private set; }
        public int NeedsReview { get; private set; }
        public int Pending { get; private set; }
        public int Failed { get; private set; }
        public int Done { get; private set; }
        public int DirectFiles { get; private set; }
        public long SizeBytes { get; private set; }
        /// <summary>Set from the current user's <see cref="DirectoryPreference"/>s after the tree is built.</summary>
        public bool ExpectedLow { get; set; }
        public IReadOnlyCollection<DirectoryMatchNode> Children => _children.Values;

        public DirectoryMatchNode GetOrAddChild(string name, string path)
        {
            if (!_children.TryGetValue(name, out var child))
            {
                child = new DirectoryMatchNode(name, path);
                _children[name] = child;
            }

            return child;
        }

        public void AddDirectFile() => DirectFiles++;

        public void Accumulate(EnrichmentStatus enrichment, LibraryBuildStatus build, long fileSizeBytes = 0)
        {
            Total++;
            SizeBytes += fileSizeBytes;
            switch (enrichment)
            {
                case EnrichmentStatus.Matched:
                    Matched++;
                    break;
                case EnrichmentStatus.NeedsReview:
                    NeedsReview++;
                    break;
                case EnrichmentStatus.Failed:
                    Failed++;
                    break;
                default:
                    Pending++;
                    break;
            }

            if (build == LibraryBuildStatus.Done)
            {
                Done++;
            }
        }

        public object ToDto() => new
        {
            Name,
            Path,
            Total,
            Matched,
            NeedsReview,
            Pending,
            Failed,
            Done,
            DirectFileCount = DirectFiles,
            SizeBytes,
            ExpectedLow,
            NotMatched = Total - Matched,
            MatchedPct = Total > 0 ? Math.Round(100.0 * Matched / Total, 1) : 0,
            // Worst-offending folders first so the largest review backlogs surface at the top.
            Children = _children.Values
                .OrderByDescending(c => c.Total - c.Matched)
                .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Select(c => c.ToDto())
                .ToList(),
        };
    }

    /// <summary>
    /// One owner-scoped "story of the hoard" payload powering the Stats overview page: how much of the
    /// source made it into the library, what enrichment added (covers, lyrics), how the Spotify-liked →
    /// wishlist → download → library funnel converted, plus library totals, top artists/albums and
    /// enrichment-quality breakdowns. All queries ride the EF global query filter (current user only),
    /// so no manual demo/tenant exclusion is needed.
    /// <see cref="LibraryInsightsReport"/> shapes the payload from the query results below.
    /// </summary>
    internal static async Task<IResult> GetInsights(MusicHoarderDbContext db)
    {
        var active = db.Songs.AsNoTracking().Where(s => s.DeletedAtUtc == null);

        // Single pass over active Songs grouped by Extension: rolls up active scalar counts,
        // built-library scalar counts, and per-extension counts in memory across the small set
        // of distinct file extensions.
        var songRows = await active
            .GroupBy(s => s.Extension)
            .Select(g => new
            {
                Ext = g.Key,
                Indexed = g.Count(),
                Fingerprinted = g.Count(s => s.HasFingerprint),
                Matched = g.Count(s => s.EnrichmentStatus == EnrichmentStatus.Matched),
                NeedsReview = g.Count(s => s.EnrichmentStatus == EnrichmentStatus.NeedsReview),
                FailedEnrich = g.Count(s => s.EnrichmentStatus == EnrichmentStatus.Failed),
                PendingEnrich = g.Count(s => s.EnrichmentStatus == EnrichmentStatus.Pending),
                LyricsFetched = g.Count(s => s.LyricsStatus == LyricsStatus.Fetched),
                LyricsInstrumental = g.Count(s => s.LyricsStatus == LyricsStatus.Instrumental),
                LyricsNotFound = g.Count(s => s.LyricsStatus == LyricsStatus.NotFound),
                LyricsNotFetched = g.Count(s => s.LyricsStatus == LyricsStatus.NotFetched),
                LyricsFailed = g.Count(s => s.LyricsStatus == LyricsStatus.Failed),
                WithMbid = g.Count(s => s.MusicBrainzId != null && s.MusicBrainzId != ""),
                WithSpotify = g.Count(s => s.SpotifyId != null && s.SpotifyId != ""),
                WithIsrc = g.Count(s => s.Isrc != null && s.Isrc != ""),
                ManualApprovals = g.Count(s => s.IsManuallyApproved),
                Duplicates = g.Count(s => s.IsDuplicate),
                Conf90 = g.Count(s => s.EnrichmentStatus == EnrichmentStatus.Matched && s.MatchConfidence >= 0.9),
                Conf75 = g.Count(s => s.EnrichmentStatus == EnrichmentStatus.Matched && s.MatchConfidence >= 0.75 && s.MatchConfidence < 0.9),
                ConfLow = g.Count(s => s.EnrichmentStatus == EnrichmentStatus.Matched && s.MatchConfidence != null && s.MatchConfidence < 0.75),
                OldestIndexed = g.Min(s => s.IndexedAtUtc),
                NewestIndexed = g.Max(s => s.IndexedAtUtc),
                InLibrary = g.Count(s => s.LibraryBuildStatus == LibraryBuildStatus.Done && (s.DestinationPath != null || s.AudioAssetId != null)),
                WithCover = g.Count(s => s.LibraryBuildStatus == LibraryBuildStatus.Done && (s.DestinationPath != null || s.AudioAssetId != null) && s.HasCoverArt),
                WithLyrics = g.Count(s => s.LibraryBuildStatus == LibraryBuildStatus.Done && (s.DestinationPath != null || s.AudioAssetId != null) && s.LyricsStatus == LyricsStatus.Fetched),
                DurationSeconds = g.Sum(s => s.LibraryBuildStatus == LibraryBuildStatus.Done && (s.DestinationPath != null || s.AudioAssetId != null) ? (s.DurationSeconds ?? 0) : 0),
                Bytes = g.Sum(s => s.LibraryBuildStatus == LibraryBuildStatus.Done && (s.DestinationPath != null || s.AudioAssetId != null) ? s.FileSizeBytes : 0L),
            })
            .ToListAsync();

        var a = songRows.Count == 0
            ? null
            : new InsightsSongCounts
            {
                Indexed = songRows.Sum(r => r.Indexed),
                Fingerprinted = songRows.Sum(r => r.Fingerprinted),
                Matched = songRows.Sum(r => r.Matched),
                NeedsReview = songRows.Sum(r => r.NeedsReview),
                FailedEnrich = songRows.Sum(r => r.FailedEnrich),
                PendingEnrich = songRows.Sum(r => r.PendingEnrich),
                LyricsFetched = songRows.Sum(r => r.LyricsFetched),
                LyricsInstrumental = songRows.Sum(r => r.LyricsInstrumental),
                LyricsNotFound = songRows.Sum(r => r.LyricsNotFound),
                LyricsNotFetched = songRows.Sum(r => r.LyricsNotFetched),
                LyricsFailed = songRows.Sum(r => r.LyricsFailed),
                WithMbid = songRows.Sum(r => r.WithMbid),
                WithSpotify = songRows.Sum(r => r.WithSpotify),
                WithIsrc = songRows.Sum(r => r.WithIsrc),
                ManualApprovals = songRows.Sum(r => r.ManualApprovals),
                Duplicates = songRows.Sum(r => r.Duplicates),
                Conf90 = songRows.Sum(r => r.Conf90),
                Conf75 = songRows.Sum(r => r.Conf75),
                ConfLow = songRows.Sum(r => r.ConfLow),
                OldestIndexed = songRows.Min(r => r.OldestIndexed),
                NewestIndexed = songRows.Max(r => r.NewestIndexed),
            };

        var inLibraryTotal = songRows.Sum(r => r.InLibrary);
        var b = inLibraryTotal == 0
            ? null
            : new InsightsBuiltCounts
            {
                InLibrary = inLibraryTotal,
                WithCover = songRows.Sum(r => r.WithCover),
                WithLyrics = songRows.Sum(r => r.WithLyrics),
                DurationSeconds = songRows.Sum(r => r.DurationSeconds),
                Bytes = songRows.Sum(r => r.Bytes),
            };

        var byExtRaw = songRows
            .Select(r => new InsightsExtensionCount(r.Ext, r.Indexed))
            .ToList();

        // Album covers MusicHoarder physically wrote into the destination library (one per album folder).
        // The original source file's cover state isn't recorded, so this audit-log count is the honest
        // "covers we added" figure (vs library coverage %, which is the WithCover/InLibrary ratio below).
        var albumCoversAdded = await db.LibraryWriteEvents
            .AsNoTracking()
            .Where(e => e.Kind == LibraryWriteEventKind.AlbumCoverWritten && e.AlbumFolder != null)
            .Select(e => e.AlbumFolder!)
            .Distinct()
            .CountAsync();

        // Single pass over WishlistItems computing both LikedSongs and all-wishlist counts.
        // "In the library" = the linked downloaded song is built and live in the destination.
        var wishlistRow = await db.WishlistItems
            .AsNoTracking()
            .GroupBy(_ => 1)
            .Select(g => new
            {
                AllTotal = g.Count(),
                AllInLibrary = g.Count(w => w.DownloadedSong != null && w.DownloadedSong.DeletedAtUtc == null && w.DownloadedSong.LibraryBuildStatus == LibraryBuildStatus.Done && (w.DownloadedSong.DestinationPath != null || w.DownloadedSong.AudioAssetId != null)),
                AllDownloaded = g.Count(w => w.Status == WishlistItemStatus.Downloaded || w.DownloadedSongId != null),
                LikedTotal = g.Count(w => w.WishlistSource != null && w.WishlistSource.SourceType == WishlistSourceType.LikedSongs),
                LikedInLibrary = g.Count(w => w.WishlistSource != null && w.WishlistSource.SourceType == WishlistSourceType.LikedSongs && w.DownloadedSong != null && w.DownloadedSong.DeletedAtUtc == null && w.DownloadedSong.LibraryBuildStatus == LibraryBuildStatus.Done && (w.DownloadedSong.DestinationPath != null || w.DownloadedSong.AudioAssetId != null)),
                LikedDownloaded = g.Count(w => w.WishlistSource != null && w.WishlistSource.SourceType == WishlistSourceType.LikedSongs && (w.Status == WishlistItemStatus.Downloaded || w.DownloadedSongId != null)),
                LikedSkippedOwned = g.Count(w => w.WishlistSource != null && w.WishlistSource.SourceType == WishlistSourceType.LikedSongs && w.Status == WishlistItemStatus.SkippedOwned),
                LikedDownloading = g.Count(w => w.WishlistSource != null && w.WishlistSource.SourceType == WishlistSourceType.LikedSongs && w.Status == WishlistItemStatus.Downloading),
                LikedPending = g.Count(w => w.WishlistSource != null && w.WishlistSource.SourceType == WishlistSourceType.LikedSongs && w.Status == WishlistItemStatus.Pending),
                LikedNotFound = g.Count(w => w.WishlistSource != null && w.WishlistSource.SourceType == WishlistSourceType.LikedSongs && w.Status == WishlistItemStatus.NotFound),
                LikedFailed = g.Count(w => w.WishlistSource != null && w.WishlistSource.SourceType == WishlistSourceType.LikedSongs && w.Status == WishlistItemStatus.Failed),
            })
            .SingleOrDefaultAsync();

        var liked = wishlistRow is null || wishlistRow.LikedTotal == 0
            ? null
            : new InsightsLikedCounts
            {
                Total = wishlistRow.LikedTotal,
                InLibrary = wishlistRow.LikedInLibrary,
                Downloaded = wishlistRow.LikedDownloaded,
                SkippedOwned = wishlistRow.LikedSkippedOwned,
                Downloading = wishlistRow.LikedDownloading,
                Pending = wishlistRow.LikedPending,
                NotFound = wishlistRow.LikedNotFound,
                Failed = wishlistRow.LikedFailed,
            };

        var wishAll = wishlistRow is null
            ? null
            : new InsightsWishlistCounts
            {
                Total = wishlistRow.AllTotal,
                InLibrary = wishlistRow.AllInLibrary,
                Downloaded = wishlistRow.AllDownloaded,
            };

        var wishlistSources = await db.WishlistSources.AsNoTracking().CountAsync();

        // Per-provider match counts (SongProviderAttempt is owner-scoped via its Song.OwnerUserId filter).
        var providerRaw = await db.SongProviderAttempts
            .AsNoTracking()
            .GroupBy(p => p.Provider)
            .Select(g => new InsightsProviderCount(
                g.Key,
                g.Count(),
                g.Count(x => x.Status == ProviderAttemptStatus.Matched)))
            .ToListAsync();

        // Top-8 artists, top-8 albums, and distinct artist/album counts computed database-side.
        var (topArtists, topAlbums, distinctArtists, distinctAlbums) = inLibraryTotal == 0
            ? (Array.Empty<InsightsTopArtist>(), Array.Empty<InsightsTopAlbum>(), 0, 0)
            : await QueryBuiltTopAndDistinctAsync(db, active);

        return Results.Ok(LibraryInsightsReport.Build(
            new LibraryInsightsInputs
            {
                Songs = a,
                Built = b,
                AlbumCoversAdded = albumCoversAdded,
                Liked = liked,
                Wishlist = wishAll,
                WishlistSources = wishlistSources,
                SongsByExtension = byExtRaw,
                AttemptsByProvider = providerRaw,
                TopArtists = topArtists,
                TopAlbums = topAlbums,
                DistinctArtists = distinctArtists,
                DistinctAlbums = distinctAlbums,
            },
            DateTime.UtcNow));
    }

    private sealed class InsightsTopRow
    {
        public string Kind { get; init; } = "";
        public string Name { get; init; } = "";
        public string Artist { get; init; } = "";
        public int Tracks { get; init; }
    }

    private static async Task<(IReadOnlyList<InsightsTopArtist> TopArtists, IReadOnlyList<InsightsTopAlbum> TopAlbums, int DistinctArtists, int DistinctAlbums)> QueryBuiltTopAndDistinctAsync(
        MusicHoarderDbContext db,
        IQueryable<SongMetadata> active)
    {
        if (db.Database.IsRelational())
        {
            const int doneStatus = (int)LibraryBuildStatus.Done;
            var ownerId = db.CurrentFilterUserId;

            List<InsightsTopRow> rows;
            if (ownerId is { } filterOwnerId)
            {
                rows = await db.Database
                    .SqlQuery<InsightsTopRow>($"""
                        WITH built AS (
                            SELECT
                                BTRIM(COALESCE("AlbumArtist", "Artist", ''), E' \t\r\n') AS artist_raw,
                                BTRIM(COALESCE("Album", ''), E' \t\r\n') AS album_raw
                            FROM "Songs"
                            WHERE "DeletedAtUtc" IS NULL
                              AND "OwnerUserId" = {filterOwnerId}
                              AND "LibraryBuildStatus" = {doneStatus}
                              AND ("DestinationPath" IS NOT NULL OR "AudioAssetId" IS NOT NULL)
                        ),
                        artist_groups AS (
                            SELECT
                                LOWER(artist_raw) AS k,
                                MIN(artist_raw COLLATE "C") AS name,
                                COUNT(*)::int AS tracks
                            FROM built
                            WHERE artist_raw <> ''
                            GROUP BY LOWER(artist_raw)
                        ),
                        album_groups AS (
                            SELECT
                                LOWER(album_raw) AS ak,
                                LOWER(artist_raw) AS ark,
                                MIN(album_raw COLLATE "C") AS album,
                                MIN(artist_raw COLLATE "C") AS artist,
                                COUNT(*)::int AS tracks
                            FROM built
                            WHERE album_raw <> ''
                            GROUP BY LOWER(album_raw), LOWER(artist_raw)
                        )
                        (
                            SELECT 'artist' AS "Kind", name AS "Name", '' AS "Artist", tracks AS "Tracks"
                            FROM artist_groups
                            ORDER BY tracks DESC, k COLLATE "C" ASC
                            LIMIT 8
                        )
                        UNION ALL
                        (
                            SELECT 'album' AS "Kind", album AS "Name", artist AS "Artist", tracks AS "Tracks"
                            FROM album_groups
                            ORDER BY tracks DESC, ak COLLATE "C" ASC, ark COLLATE "C" ASC
                            LIMIT 8
                        )
                        UNION ALL
                        SELECT 'distinct_artists' AS "Kind", '' AS "Name", '' AS "Artist", COUNT(*)::int AS "Tracks"
                        FROM artist_groups
                        UNION ALL
                        SELECT 'distinct_albums' AS "Kind", '' AS "Name", '' AS "Artist", COUNT(*)::int AS "Tracks"
                        FROM album_groups
                        """)
                    .ToListAsync();
            }
            else
            {
                rows = await db.Database
                    .SqlQuery<InsightsTopRow>($"""
                        WITH built AS (
                            SELECT
                                BTRIM(COALESCE("AlbumArtist", "Artist", ''), E' \t\r\n') AS artist_raw,
                                BTRIM(COALESCE("Album", ''), E' \t\r\n') AS album_raw
                            FROM "Songs"
                            WHERE "DeletedAtUtc" IS NULL
                              AND "LibraryBuildStatus" = {doneStatus}
                              AND ("DestinationPath" IS NOT NULL OR "AudioAssetId" IS NOT NULL)
                        ),
                        artist_groups AS (
                            SELECT
                                LOWER(artist_raw) AS k,
                                MIN(artist_raw COLLATE "C") AS name,
                                COUNT(*)::int AS tracks
                            FROM built
                            WHERE artist_raw <> ''
                            GROUP BY LOWER(artist_raw)
                        ),
                        album_groups AS (
                            SELECT
                                LOWER(album_raw) AS ak,
                                LOWER(artist_raw) AS ark,
                                MIN(album_raw COLLATE "C") AS album,
                                MIN(artist_raw COLLATE "C") AS artist,
                                COUNT(*)::int AS tracks
                            FROM built
                            WHERE album_raw <> ''
                            GROUP BY LOWER(album_raw), LOWER(artist_raw)
                        )
                        (
                            SELECT 'artist' AS "Kind", name AS "Name", '' AS "Artist", tracks AS "Tracks"
                            FROM artist_groups
                            ORDER BY tracks DESC, k COLLATE "C" ASC
                            LIMIT 8
                        )
                        UNION ALL
                        (
                            SELECT 'album' AS "Kind", album AS "Name", artist AS "Artist", tracks AS "Tracks"
                            FROM album_groups
                            ORDER BY tracks DESC, ak COLLATE "C" ASC, ark COLLATE "C" ASC
                            LIMIT 8
                        )
                        UNION ALL
                        SELECT 'distinct_artists' AS "Kind", '' AS "Name", '' AS "Artist", COUNT(*)::int AS "Tracks"
                        FROM artist_groups
                        UNION ALL
                        SELECT 'distinct_albums' AS "Kind", '' AS "Name", '' AS "Artist", COUNT(*)::int AS "Tracks"
                        FROM album_groups
                        """)
                    .ToListAsync();
            }

            var topArtists = new List<InsightsTopArtist>(8);
            var topAlbums = new List<InsightsTopAlbum>(8);
            var distinctArtists = 0;
            var distinctAlbums = 0;

            foreach (var row in rows)
            {
                switch (row.Kind)
                {
                    case "artist":
                        topArtists.Add(new InsightsTopArtist(row.Name, row.Tracks));
                        break;
                    case "album":
                        topAlbums.Add(new InsightsTopAlbum(row.Name, row.Artist, row.Tracks));
                        break;
                    case "distinct_artists":
                        distinctArtists = row.Tracks;
                        break;
                    case "distinct_albums":
                        distinctAlbums = row.Tracks;
                        break;
                }
            }

            return (topArtists, topAlbums, distinctArtists, distinctAlbums);
        }

        // EF Core InMemory fallback: evaluate the same case-insensitive grouping and ordinal
        // display-name selection rules as the PostgreSQL CTE without hitting EF InMemory's
        // GroupBy→First translation limitation.
        var builtRows = await active
            .Where(s => s.LibraryBuildStatus == LibraryBuildStatus.Done && (s.DestinationPath != null || s.AudioAssetId != null))
            .Select(s => new { s.AlbumArtist, s.Artist, s.Album })
            .ToListAsync();

        static string TrimArtist(string? albumArtist, string? artist) => (albumArtist ?? artist ?? "").Trim();

        var artistGroups = builtRows
            .Select(r => TrimArtist(r.AlbumArtist, r.Artist))
            .Where(n => n.Length > 0)
            .GroupBy(n => n.ToLowerInvariant(), StringComparer.Ordinal)
            .Select(g => new
            {
                Key = g.Key,
                Name = g.OrderBy(n => n, StringComparer.Ordinal).First(),
                Tracks = g.Count(),
            })
            .ToList();

        var inMemTopArtists = artistGroups
            .OrderByDescending(x => x.Tracks)
            .ThenBy(x => x.Key, StringComparer.Ordinal)
            .Take(8)
            .Select(x => new InsightsTopArtist(x.Name, x.Tracks))
            .ToList();

        var albumGroups = builtRows
            .Where(r => !string.IsNullOrWhiteSpace(r.Album))
            .Select(r => new
            {
                Album = r.Album!.Trim(),
                Artist = TrimArtist(r.AlbumArtist, r.Artist),
            })
            .GroupBy(x => (AlbumKey: x.Album.ToLowerInvariant(), ArtistKey: x.Artist.ToLowerInvariant()))
            .Select(g => new
            {
                g.Key.AlbumKey,
                g.Key.ArtistKey,
                Album = g.Select(x => x.Album).OrderBy(a => a, StringComparer.Ordinal).First(),
                Artist = g.Select(x => x.Artist).OrderBy(a => a, StringComparer.Ordinal).First(),
                Tracks = g.Count(),
            })
            .ToList();

        var inMemTopAlbums = albumGroups
            .OrderByDescending(x => x.Tracks)
            .ThenBy(x => x.AlbumKey, StringComparer.Ordinal)
            .ThenBy(x => x.ArtistKey, StringComparer.Ordinal)
            .Take(8)
            .Select(x => new InsightsTopAlbum(x.Album, x.Artist, x.Tracks))
            .ToList();

        return (inMemTopArtists, inMemTopAlbums, artistGroups.Count, albumGroups.Count);
    }

    internal static async Task<IResult> GetStats(MusicHoarderDbContext db)
    {
        // Single table scan grouped by Extension for all scalar aggregates and extension counts
        // (uses stored HasFingerprint so Fingerprint TOAST values are never detoasted).
        var rows = await db.Songs.AsNoTracking()
            .GroupBy(s => s.Extension)
            .Select(g => new
            {
                Extension = g.Key,
                TotalCount = g.Count(s => s.DeletedAtUtc == null),
                DeletedCount = g.Count(s => s.DeletedAtUtc != null),
                TotalBytes = g.Sum(s => s.DeletedAtUtc == null ? s.FileSizeBytes : 0L),
                TotalDurationSeconds = g.Sum(s => s.DeletedAtUtc == null && s.DurationSeconds != null ? s.DurationSeconds.Value : 0L),
                TrackCountWithDuration = g.Count(s => s.DeletedAtUtc == null && s.DurationSeconds != null),
                WithFingerprint = g.Count(s => s.DeletedAtUtc == null && s.HasFingerprint),
                WithMusicBrainzId = g.Count(s => s.DeletedAtUtc == null && s.MusicBrainzId != null && s.MusicBrainzId != ""),
                WithSpotifyId = g.Count(s => s.DeletedAtUtc == null && s.SpotifyId != null && s.SpotifyId != ""),
                WithIsrc = g.Count(s => s.DeletedAtUtc == null && s.Isrc != null && s.Isrc != ""),
                WithArtist = g.Count(s => s.DeletedAtUtc == null && s.Artist != null && s.Artist != ""),
                WithAlbum = g.Count(s => s.DeletedAtUtc == null && s.Album != null && s.Album != ""),
                WithTitle = g.Count(s => s.DeletedAtUtc == null && s.Title != null && s.Title != ""),
                OldestIndexed = g.Min(s => s.DeletedAtUtc == null ? (DateTime?)s.IndexedAtUtc : null),
                NewestIndexed = g.Max(s => s.DeletedAtUtc == null ? (DateTime?)s.IndexedAtUtc : null),
                OldestModified = g.Min(s => s.DeletedAtUtc == null ? (DateTime?)s.LastModifiedUtc : null),
                NewestModified = g.Max(s => s.DeletedAtUtc == null ? (DateTime?)s.LastModifiedUtc : null),
            })
            .ToListAsync();

        var totalCount = rows.Sum(r => r.TotalCount);
        var deletedCount = rows.Sum(r => r.DeletedCount);
        var totalBytes = rows.Sum(r => r.TotalBytes);
        var totalDurationSeconds = rows.Sum(r => r.TotalDurationSeconds);
        var trackCountWithDuration = rows.Sum(r => r.TrackCountWithDuration);
        var withFingerprint = rows.Sum(r => r.WithFingerprint);
        var withMusicBrainzId = rows.Sum(r => r.WithMusicBrainzId);
        var withSpotifyId = rows.Sum(r => r.WithSpotifyId);
        var withIsrc = rows.Sum(r => r.WithIsrc);
        var withArtist = rows.Sum(r => r.WithArtist);
        var withAlbum = rows.Sum(r => r.WithAlbum);
        var withTitle = rows.Sum(r => r.WithTitle);
        var oldestIndexed = rows.Count == 0 ? null : rows.Min(r => r.OldestIndexed);
        var newestIndexed = rows.Count == 0 ? null : rows.Max(r => r.NewestIndexed);
        var oldestModified = rows.Count == 0 ? null : rows.Min(r => r.OldestModified);
        var newestModified = rows.Count == 0 ? null : rows.Max(r => r.NewestModified);

        var byExtension = rows
            .Where(r => r.TotalCount > 0)
            .GroupBy(r => r.Extension?.ToLowerInvariant() ?? "")
            .Select(g => new { Extension = g.Key, Count = g.Sum(x => x.TotalCount) })
            .OrderByDescending(x => x.Count)
            .ToList();

        var stats = new
        {
            Tracks = new
            {
                Total = totalCount,
                Deleted = deletedCount,
            },
            Storage = totalCount == 0
                ? null
                : new
                {
                    TotalBytes = totalBytes,
                    TotalGiB = Math.Round(totalBytes / (1024.0 * 1024.0 * 1024.0), 2),
                    AverageBytesPerTrack = totalBytes / totalCount,
                },
            Duration = trackCountWithDuration == 0
                ? null
                : new
                {
                    TotalSeconds = totalDurationSeconds,
                    TotalHours = Math.Round(totalDurationSeconds / 3600.0, 1),
                    TracksWithDuration = trackCountWithDuration,
                    AverageSecondsPerTrack = (double?)Math.Round(totalDurationSeconds / (double)trackCountWithDuration, 1),
                },
            ByExtension = byExtension,
            Enrichment = totalCount == 0
                ? null
                : new
                {
                    WithFingerprint = withFingerprint,
                    WithMusicBrainzId = withMusicBrainzId,
                    WithSpotifyId = withSpotifyId,
                    WithIsrc = withIsrc,
                    WithArtist = withArtist,
                    WithAlbum = withAlbum,
                    WithTitle = withTitle,
                    FingerprintPct = Math.Round(100.0 * withFingerprint / totalCount, 1),
                    MusicBrainzPct = Math.Round(100.0 * withMusicBrainzId / totalCount, 1),
                },
            IndexWindow = totalCount == 0
                ? null
                : new
                {
                    OldestIndexedUtc = oldestIndexed!.Value,
                    NewestIndexedUtc = newestIndexed!.Value,
                    OldestFileModifiedUtc = oldestModified!.Value,
                    NewestFileModifiedUtc = newestModified!.Value,
                },
        };

        return Results.Ok(stats);
    }

    internal static async Task<IResult> GetOverview(
        MusicHoarderDbContext db,
        IOptions<MusicEnricherOptions> options,
        ScanProgressTracker scanTracker,
        FingerprintProgressTracker fingerprintTracker,
        EnrichmentProgressTracker enrichmentTracker,
        JobManager jobManager,
        ICurrentUserAccessor currentUser)
    {
        var opts = options.Value;
        // Host paths and process-wide pipeline state are for admins only, as in the settings endpoint.
        var isAdmin = currentUser.User?.IsAdmin == true;
        var active = db.Songs.Where(s => s.DeletedAtUtc == null);

        var (counts, newestIndexed) = await PipelineSnapshot.ComputeOverviewCountsAsync(active);

        var scanState = isAdmin ? scanTracker.GetCurrent() : null;
        var scanRunning = scanState is { IsComplete: false };
        var fingerprintState = isAdmin ? fingerprintTracker.GetCurrent() : null;
        var fingerprintRunning = fingerprintState is { IsComplete: false };
        var enrichmentState = isAdmin ? enrichmentTracker.GetCurrent() : null;
        var enrichmentRunning = enrichmentState is { IsComplete: false };
        // A build-only run has no scan, fingerprint or enrichment state, but the shell still has to
        // see it as running to start the live progress stream.
        var buildRunning = isAdmin && jobManager.GetStepSnapshot(JobType.Build).Status == "Running";

        var now = DateTime.UtcNow;
        var activities = await PipelineSnapshot.ComputeRecentActivityAsync(active, 50);

        var startedAt = scanState?.StartedAt ?? newestIndexed ?? now;

        var overview = new
        {
            SourcePath = isAdmin ? opts.SourceDirectory : string.Empty,
            DestinationPath = isAdmin ? opts.DestinationDirectory : string.Empty,
            Scan = scanState == null ? null : new
            {
                scanState.ScanId,
                scanState.TotalFiles,
                scanState.Processed,
                scanState.NewFiles,
                scanState.ChangedFiles,
                scanState.SkippedFiles,
                scanState.FailedFiles,
                scanState.IsComplete,
                scanState.StartedAt,
                scanState.CompletedAt,
            },
            Job = new
            {
                Status = scanRunning || fingerprintRunning || enrichmentRunning || buildRunning ? "running" : "completed",
                StartedAt = startedAt,
                TracksDiscovered = counts.Discovered,
                TracksProcessed = counts.Processed,
                TracksFingerprinted = counts.Fingerprinted,
                TracksEnriched = counts.Enriched,
                TracksBuildEligible = counts.BuildEligible,
                TracksCopied = counts.Copied,
                TracksReview = counts.Review,
                TracksFailed = counts.Failed,
            },
            Fingerprint = fingerprintState is { IsComplete: false } ? new
            {
                fingerprintState.RunId,
                fingerprintState.TotalTracks,
                fingerprintState.Processed,
                fingerprintState.Fingerprinted,
                fingerprintState.Failed,
                fingerprintState.IsComplete,
                fingerprintState.StartedAt,
                fingerprintState.CompletedAt,
            } : null,
            Enrichment = enrichmentState is { IsComplete: false } ? new
            {
                enrichmentState.RunId,
                enrichmentState.TotalTracks,
                enrichmentState.Processed,
                enrichmentState.Enriched,
                enrichmentState.Failed,
                enrichmentState.NeedsReview,
                enrichmentState.IsComplete,
                enrichmentState.StartedAt,
                enrichmentState.CompletedAt,
            } : null,
            RecentActivity = activities.Select(a => Jobs.RecentActivity.ToWire(a, now)),
        };

        return Results.Ok(overview);
    }
}
