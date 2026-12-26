using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;

namespace MusicHoarder.Api.Endpoints;

public static class LibraryFoldersEndpoints
{
    private const string UnknownArtist = "Unknown Artist";

    public static IEndpointRouteBuilder MapLibraryFoldersEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/library/folders", GetLibraryFolders)
            .WithName("GetLibraryFolders")
            .WithSummary("Relative destination folder tree for the caller's authorized playable library.")
            .WithTags("Library");

        app.MapGet("/api/library/folders/tracks", GetLibraryFolderTracks)
            .WithName("GetLibraryFolderTracks")
            .WithSummary("Playable tracks inside a relative destination folder (immediate children or recursive).")
            .WithTags("Library");

        return app;
    }

    internal static async Task<IResult> GetLibraryFolders(
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        IOptionsMonitor<MusicEnricherOptions> options,
        ICurrentUserAccessor currentUser,
        CancellationToken ct)
    {
        var scope = await scopeResolver.ResolveAsync(db, ct);
        var roots = DestinationRootsFor(currentUser.User, options.CurrentValue);
        var rows = new List<FolderTreeSongRow>();

        foreach (var slice in scope.Slices)
        {
            var sliceRows = await PlayableDestinationSongs(scope.SongsFor(db, slice))
                .Select(s => new FolderTreeSongRow(
                    s.DestinationPath!,
                    s.DurationSeconds ?? (s.DurationMs.HasValue ? s.DurationMs.Value / 1000 : 0),
                    s.LibraryBuiltAtUtc ?? s.AcquiredAtUtc ?? s.IndexedAtUtc))
                .ToListAsync(ct);

            rows.AddRange(sliceRows);
        }

        var root = BuildFolderTree(rows, roots);
        return Results.Ok(root.ToDto());
    }

    internal static async Task<IResult> GetLibraryFolderTracks(
        string? path,
        bool? recursive,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        IOptionsMonitor<MusicEnricherOptions> options,
        ICurrentUserAccessor currentUser,
        CancellationToken ct)
    {
        if (!TryNormalizeRelativeFolderPath(path, out var targetPath))
        {
            return Results.BadRequest(new
            {
                error = "invalid_folder_path",
                message = "Folder path must be a relative path without parent traversal segments.",
            });
        }

        var includeSubfolders = recursive ?? false;
        var scope = await scopeResolver.ResolveAsync(db, ct);
        var roots = DestinationRootsFor(currentUser.User, options.CurrentValue);
        var matched = new List<(string RelativeDirectory, FolderTrackRow Row)>();

        foreach (var slice in scope.Slices)
        {
            var sliceRows = await PlayableDestinationSongs(scope.SongsFor(db, slice))
                .Select(s => new FolderTrackRow(
                    s.Id,
                    s.DestinationPath!,
                    s.SourcePath,
                    s.FileName,
                    s.Title,
                    s.Artist,
                    s.AlbumArtist,
                    s.Album,
                    s.TrackNumber,
                    s.DiscNumber,
                    s.DurationSeconds ?? (s.DurationMs.HasValue ? s.DurationMs.Value / 1000 : null),
                    s.Extension,
                    s.HasCoverArt,
                    s.LastModifiedUtc,
                    s.LibraryBuiltAtUtc,
                    s.CoverUpdatedAtUtc,
                    s.ReplayGainTrackGain,
                    s.ReplayGainTrackPeak,
                    s.ReplayGainAlbumGain,
                    s.ReplayGainAlbumPeak,
                    s.LibraryBuiltAtUtc ?? s.AcquiredAtUtc ?? s.IndexedAtUtc))
                .ToListAsync(ct);

            foreach (var row in sliceRows)
            {
                if (!TryExtractRelativeDirectory(row.DestinationPath, roots, out var segments))
                    continue;

                var relativeDir = string.Join('/', segments);
                if (!MatchesTargetFolder(relativeDir, targetPath, includeSubfolders))
                    continue;

                matched.Add((relativeDir, row));
            }
        }

        var ordered = includeSubfolders
            ? matched
                .OrderBy(x => x.RelativeDirectory, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Row.DiscNumber ?? 1)
                .ThenBy(x => x.Row.TrackNumber ?? int.MaxValue)
                .ThenBy(x => x.Row.Title ?? x.Row.FileName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Row.FileName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Row.Id)
            : matched
                .OrderBy(x => x.Row.DiscNumber ?? 1)
                .ThenBy(x => x.Row.TrackNumber ?? int.MaxValue)
                .ThenBy(x => x.Row.Title ?? x.Row.FileName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Row.FileName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Row.Id);

        var tracks = ordered
            .Select(x => ToTrackDto(x.Row))
            .ToList();

        var totalDurationSeconds = tracks.Sum(t => Math.Max(0, t.DurationSeconds ?? 0));
        return Results.Ok(new LibraryFolderTracksResponse(
            targetPath,
            includeSubfolders,
            tracks.Count,
            totalDurationSeconds,
            tracks));
    }

    private static IQueryable<SongMetadata> PlayableDestinationSongs(IQueryable<SongMetadata> query) =>
        query.Where(s =>
            s.DeletedAtUtc == null
            && !s.IsDuplicate
            && !string.IsNullOrWhiteSpace(s.DestinationPath)
            && (s.LibraryBuildStatus == LibraryBuildStatus.Done
                || s.EnrichmentStatus == EnrichmentStatus.Matched));

    internal static IReadOnlyList<string> DestinationRootsFor(CurrentUser? user, MusicEnricherOptions options)
    {
        var roots = new List<string>(2);
        var destination = NormalizePath(options.DestinationDirectory);
        if (destination.Length > 0)
            roots.Add(destination);

        if (user?.IsDemo == true)
        {
            var demoMedia = NormalizePath(options.DemoMediaDirectory);
            if (demoMedia.Length > 0
                && !roots.Contains(demoMedia, StringComparer.OrdinalIgnoreCase))
            {
                roots.Add(demoMedia);
            }
        }

        return roots;
    }

    internal static LibraryFolderNode BuildFolderTree(
        IEnumerable<FolderTreeSongRow> rows,
        IReadOnlyList<string> destinationRoots)
    {
        var root = new LibraryFolderNode("All folders", string.Empty);

        foreach (var row in rows)
        {
            if (!TryExtractRelativeDirectory(row.DestinationPath, destinationRoots, out var segments))
                continue;

            var durationSeconds = Math.Max(0, row.DurationSeconds ?? 0);
            var node = root;
            node.Accumulate(durationSeconds, row.AddedAtUtc);

            var cumulative = string.Empty;
            foreach (var segment in segments)
            {
                cumulative = cumulative.Length == 0 ? segment : $"{cumulative}/{segment}";
                node = node.GetOrAddChild(segment, cumulative);
                node.Accumulate(durationSeconds, row.AddedAtUtc);
            }

            node.AddDirectTrack();
        }

        return root;
    }

    internal static bool TryNormalizeRelativeFolderPath(string? path, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
            return true;

        var cleaned = path.Replace('\\', '/').Trim().Trim('/');
        if (cleaned.Length == 0)
            return true;

        var segments = cleaned.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (segment is "." or "..")
                return false;
        }

        normalized = string.Join('/', segments);
        return true;
    }

    internal static bool TryExtractRelativeDirectory(
        string? fullPath,
        IReadOnlyList<string> destinationRoots,
        out string[] segments)
    {
        segments = [];
        if (string.IsNullOrWhiteSpace(fullPath))
            return false;

        var normalized = NormalizePath(fullPath);
        var lastSlash = normalized.LastIndexOf('/');
        var directory = lastSlash >= 0 ? normalized[..lastSlash] : string.Empty;

        if (destinationRoots.Count > 0)
        {
            var matchedRoot = false;
            foreach (var root in destinationRoots)
            {
                if (root.Length == 0)
                    continue;

                if (directory.Equals(root, StringComparison.OrdinalIgnoreCase))
                {
                    directory = string.Empty;
                    matchedRoot = true;
                    break;
                }

                if (directory.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
                {
                    directory = directory[(root.Length + 1)..];
                    matchedRoot = true;
                    break;
                }
            }

            // Never leak raw host paths that live outside the configured destination root(s).
            if (!matchedRoot)
                return false;
        }
        else if (normalized.StartsWith('/') || (normalized.Length >= 2 && normalized[1] == ':'))
        {
            // Without a configured root, never expose absolute host paths.
            return false;
        }

        var parts = directory.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (part is "." or "..")
                return false;
        }

        segments = parts;
        return true;
    }

    private static bool MatchesTargetFolder(string relativeDir, string targetPath, bool recursive)
    {
        if (!recursive)
            return relativeDir.Equals(targetPath, StringComparison.OrdinalIgnoreCase);

        if (targetPath.Length == 0)
            return true;

        return relativeDir.Equals(targetPath, StringComparison.OrdinalIgnoreCase)
            || relativeDir.StartsWith(targetPath + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string? path) =>
        (path ?? string.Empty).Replace('\\', '/').Trim().TrimEnd('/');

    private static LibraryFolderTrackDto ToTrackDto(FolderTrackRow row)
    {
        var title = !string.IsNullOrWhiteSpace(row.Title)
            ? row.Title.Trim()
            : Path.GetFileNameWithoutExtension(row.FileName);
        if (string.IsNullOrWhiteSpace(title))
            title = row.FileName;

        var artist = !string.IsNullOrWhiteSpace(row.Artist)
            ? row.Artist.Trim()
            : !string.IsNullOrWhiteSpace(row.AlbumArtist)
                ? row.AlbumArtist.Trim()
                : UnknownArtist;

        string? coverVersion = null;
        string? coverUrl = null;
        if (row.HasCoverArt)
        {
            coverVersion = CoverVersionStamp.ForSong(
                row.Id,
                row.LastModifiedUtc,
                row.LibraryBuiltAtUtc,
                row.HasCoverArt,
                row.DestinationPath,
                row.SourcePath,
                row.CoverUpdatedAtUtc);
            coverUrl = $"/songs/{row.Id}/cover?v={coverVersion}";
        }

        return new LibraryFolderTrackDto(
            row.Id,
            title,
            artist,
            row.Album,
            row.TrackNumber,
            row.DiscNumber,
            row.DurationSeconds,
            row.Extension,
            row.HasCoverArt,
            coverVersion,
            coverUrl,
            row.ReplayGainTrackGain,
            row.ReplayGainTrackPeak,
            row.ReplayGainAlbumGain,
            row.ReplayGainAlbumPeak,
            row.AddedAtUtc);
    }

    internal readonly record struct FolderTreeSongRow(
        string DestinationPath,
        int? DurationSeconds,
        DateTime AddedAtUtc);

    internal sealed record FolderTrackRow(
        int Id,
        string DestinationPath,
        string SourcePath,
        string FileName,
        string? Title,
        string? Artist,
        string? AlbumArtist,
        string? Album,
        int? TrackNumber,
        int? DiscNumber,
        int? DurationSeconds,
        string? Extension,
        bool HasCoverArt,
        DateTime LastModifiedUtc,
        DateTime? LibraryBuiltAtUtc,
        DateTime? CoverUpdatedAtUtc,
        double? ReplayGainTrackGain,
        double? ReplayGainTrackPeak,
        double? ReplayGainAlbumGain,
        double? ReplayGainAlbumPeak,
        DateTime AddedAtUtc);

    internal sealed class LibraryFolderNode
    {
        private readonly Dictionary<string, LibraryFolderNode> _children = new(StringComparer.OrdinalIgnoreCase);

        public LibraryFolderNode(string name, string path)
        {
            Name = name;
            Path = path;
        }

        public string Name { get; }
        public string Path { get; }
        public int TrackCount { get; private set; }
        public int DirectTrackCount { get; private set; }
        public int TotalDurationSeconds { get; private set; }
        public DateTime? LatestAddedAtUtc { get; private set; }
        public IReadOnlyCollection<LibraryFolderNode> Children => _children.Values;

        public LibraryFolderNode GetOrAddChild(string name, string path)
        {
            if (!_children.TryGetValue(name, out var child))
            {
                child = new LibraryFolderNode(name, path);
                _children[name] = child;
            }

            return child;
        }

        public void AddDirectTrack() => DirectTrackCount++;

        public void Accumulate(int durationSeconds, DateTime addedAtUtc)
        {
            TrackCount++;
            TotalDurationSeconds += durationSeconds;
            if (LatestAddedAtUtc is null || addedAtUtc > LatestAddedAtUtc.Value)
                LatestAddedAtUtc = addedAtUtc;
        }

        public LibraryFolderNodeDto ToDto()
        {
            var children = _children.Values
                .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Select(c => c.ToDto())
                .ToList();

            return new LibraryFolderNodeDto(
                Name,
                Path,
                TrackCount,
                DirectTrackCount,
                children.Count,
                TotalDurationSeconds,
                LatestAddedAtUtc,
                children);
        }
    }

    public sealed record LibraryFolderNodeDto(
        string Name,
        string Path,
        int TrackCount,
        int DirectTrackCount,
        int SubfolderCount,
        int TotalDurationSeconds,
        DateTime? LatestAddedAtUtc,
        IReadOnlyList<LibraryFolderNodeDto> Children);

    public sealed record LibraryFolderTrackDto(
        int Id,
        string Title,
        string Artist,
        string? Album,
        int? TrackNumber,
        int? DiscNumber,
        int? DurationSeconds,
        string? Extension,
        bool HasCoverArt,
        string? CoverVersion,
        string? CoverUrl,
        double? ReplayGainTrackGain,
        double? ReplayGainTrackPeak,
        double? ReplayGainAlbumGain,
        double? ReplayGainAlbumPeak,
        DateTime AddedAtUtc);

    public sealed record LibraryFolderTracksResponse(
        string Path,
        bool Recursive,
        int Count,
        int TotalDurationSeconds,
        IReadOnlyList<LibraryFolderTrackDto> Tracks);
}
