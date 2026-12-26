using Microsoft.Extensions.Options;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Settings;

/// <summary>
/// Admin-only safe directory browser and live preflight checker for library paths.
/// Enforces rooted paths, rejects traversal segments and symlink escapes outside configured
/// <see cref="MusicEnricherOptions.AllowedPathRoots"/>, and bounds filesystem probes with timeouts.
/// </summary>
public sealed class LibraryPathBrowser(
    IOptionsMonitor<MusicEnricherOptions> options,
    JobManager jobManager)
{
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".m4a", ".aac", ".ogg", ".opus", ".wav",
        ".wma", ".aiff", ".aif", ".alac", ".ape", ".wv", ".dsf", ".dff",
    };

    private const int MaxBrowseEntries = 200;
    private const int MaxSampleAudioCount = 5000;
    private static readonly TimeSpan SampleAudioTimeout = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    public LibraryPathBrowseResult Browse(string? requestedPath)
    {
        var opts = options.CurrentValue;
        var allowedRoots = NormalizeAllowedRoots(opts.AllowedPathRoots);

        string targetPath;
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            targetPath = PickInitialBrowsePath(opts, allowedRoots);
        }
        else
        {
            var trimmed = requestedPath.Trim();
            if (!LibraryPathValidator.IsSafeAbsolutePath(trimmed))
                return LibraryPathBrowseResult.Fail("Path must be an absolute directory without '..' traversal segments.");
            if (!LibraryPathValidator.IsWithinAllowedRoots(trimmed, allowedRoots))
                return LibraryPathBrowseResult.Fail("Path is outside the allowed server mount roots.");
            targetPath = Path.GetFullPath(trimmed);
        }

        if (!Directory.Exists(targetPath))
            return LibraryPathBrowseResult.Fail($"Directory '{targetPath}' does not exist on the server.");

        if (!LibraryPathValidator.IsWithinAllowedRoots(targetPath, allowedRoots))
            return LibraryPathBrowseResult.Fail("Path resolves outside the allowed server mount roots.");

        var entries = new List<DirectoryEntryView>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(targetPath).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                if (entries.Count >= MaxBrowseEntries)
                    break;

                var name = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.'))
                    continue;

                if (!LibraryPathValidator.IsWithinAllowedRoots(dir, allowedRoots))
                    continue;

                entries.Add(new DirectoryEntryView(
                    Name: name,
                    Path: dir,
                    HasChildren: HasReadableSubdirectory(dir, allowedRoots)));
            }
        }
        catch (UnauthorizedAccessException)
        {
            return LibraryPathBrowseResult.Fail($"Permission denied reading '{targetPath}'.");
        }
        catch (IOException ex)
        {
            return LibraryPathBrowseResult.Fail($"Could not read '{targetPath}': {ex.Message}");
        }

        var parentPath = ComputeParentPath(targetPath, allowedRoots);
        var breadcrumbs = BuildBreadcrumbs(targetPath, allowedRoots);

        return LibraryPathBrowseResult.Ok(new DirectoryBrowseResponse(
            CurrentPath: targetPath,
            ParentPath: parentPath,
            Breadcrumbs: breadcrumbs,
            Entries: entries,
            AllowedRoots: allowedRoots));
    }

    public async Task<LibraryPathsPreflightResponse> PreflightAsync(
        LibraryPathsPreflightRequest? request,
        CancellationToken ct = default)
    {
        var opts = options.CurrentValue;
        var allowedRoots = NormalizeAllowedRoots(opts.AllowedPathRoots);

        var sourcePath = request?.SourceDirectory is not null ? request.SourceDirectory.Trim() : opts.SourceDirectory;
        var destPath = request?.DestinationDirectory is not null ? request.DestinationDirectory.Trim() : opts.DestinationDirectory;
        var downloadPath = request?.DownloadDirectory is not null ? request.DownloadDirectory.Trim() : opts.DownloadDirectory;

        var sourceTask = CheckPathAsync(sourcePath, requireWritable: false, countAudio: true, required: true, allowedRoots, ct);
        var destTask = CheckPathAsync(destPath, requireWritable: true, countAudio: false, required: true, allowedRoots, ct);
        var downloadTask = CheckPathAsync(downloadPath, requireWritable: true, countAudio: false, required: false, allowedRoots, ct);

        await Task.WhenAll(sourceTask, destTask, downloadTask);

        string? overlapError = null;
        if (!string.IsNullOrWhiteSpace(sourcePath)
            && !string.IsNullOrWhiteSpace(destPath)
            && LibraryPathValidator.IsSafeAbsolutePath(sourcePath)
            && LibraryPathValidator.IsSafeAbsolutePath(destPath)
            && LibraryPathValidator.PathsOverlap(sourcePath, destPath))
        {
            overlapError = "Source and Destination directories must not be the same folder or nested inside each other.";
        }

        var scanRunning = jobManager.GetRunStatus(JobType.Scan) == JobRunStatus.Running;
        var buildRunning = jobManager.GetRunStatus(JobType.Build) == JobRunStatus.Running;

        return new LibraryPathsPreflightResponse(
            Source: await sourceTask,
            Destination: await destTask,
            Download: await downloadTask,
            OverlapError: overlapError,
            ActiveJobs: new ActivePathJobsView(scanRunning, buildRunning));
    }

    private static async Task<PathPreflightView> CheckPathAsync(
        string path,
        bool requireWritable,
        bool countAudio,
        bool required,
        IReadOnlyList<string> allowedRoots,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new PathPreflightView(
                Path: string.Empty,
                Exists: false,
                Readable: false,
                Writable: false,
                SampleAudioCount: null,
                SampleAudioCountCapped: false,
                FreeSpaceBytes: null,
                Error: required ? "Path is required." : null);
        }

        if (!LibraryPathValidator.IsSafeAbsolutePath(path))
        {
            return new PathPreflightView(
                Path: path,
                Exists: false,
                Readable: false,
                Writable: false,
                SampleAudioCount: null,
                SampleAudioCountCapped: false,
                FreeSpaceBytes: null,
                Error: "Path must be an absolute directory without '..' traversal segments.");
        }

        if (!LibraryPathValidator.IsWithinAllowedRoots(path, allowedRoots))
        {
            return new PathPreflightView(
                Path: path,
                Exists: false,
                Readable: false,
                Writable: false,
                SampleAudioCount: null,
                SampleAudioCountCapped: false,
                FreeSpaceBytes: null,
                Error: "Path is outside the allowed server mount roots.");
        }

        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(ProbeTimeout);
            var probeToken = probeCts.Token;

            var exists = await Task.Run(() => Directory.Exists(path), probeToken).WaitAsync(probeToken);
            if (!exists)
            {
                return new PathPreflightView(
                    Path: path,
                    Exists: false,
                    Readable: false,
                    Writable: false,
                    SampleAudioCount: null,
                    SampleAudioCountCapped: false,
                    FreeSpaceBytes: null,
                    Error: "Directory does not exist on the server.");
            }

            var readable = await Task.Run(() => CanReadDirectory(path), probeToken).WaitAsync(probeToken);
            var writable = requireWritable
                && await Task.Run(() => CanWriteDirectory(path), probeToken).WaitAsync(probeToken);
            var freeSpaceBytes = requireWritable
                ? await Task.Run(() => TryGetAvailableFreeSpace(path), probeToken).WaitAsync(probeToken)
                : null;

            int? sampleAudioCount = null;
            var capped = false;
            if (countAudio && readable)
            {
                (sampleAudioCount, capped) = await CountSampleAudioFilesAsync(path, ct);
            }

            string? error = null;
            if (!readable)
                error = "Directory is not readable by the MusicHoarder process.";
            else if (requireWritable && !writable)
                error = "Directory is not writable by the MusicHoarder process.";

            return new PathPreflightView(
                Path: path,
                Exists: true,
                Readable: readable,
                Writable: writable,
                SampleAudioCount: sampleAudioCount,
                SampleAudioCountCapped: capped,
                FreeSpaceBytes: freeSpaceBytes,
                Error: error);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new PathPreflightView(
                Path: path,
                Exists: false,
                Readable: false,
                Writable: false,
                SampleAudioCount: null,
                SampleAudioCountCapped: false,
                FreeSpaceBytes: null,
                Error: "Timed out checking directory reachability.");
        }
        catch (Exception ex)
        {
            return new PathPreflightView(
                Path: path,
                Exists: false,
                Readable: false,
                Writable: false,
                SampleAudioCount: null,
                SampleAudioCountCapped: false,
                FreeSpaceBytes: null,
                Error: $"Could not inspect directory: {ex.Message}");
        }
    }

    private static async Task<(int Count, bool Capped)> CountSampleAudioFilesAsync(string rootPath, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(SampleAudioTimeout);
        var token = cts.Token;

        return await Task.Run(() =>
        {
            var count = 0;
            var capped = false;
            var pending = new Stack<string>();
            pending.Push(rootPath);

            while (pending.Count > 0)
            {
                if (token.IsCancellationRequested)
                {
                    capped = true;
                    break;
                }

                var dir = pending.Pop();
                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(dir);
                }
                catch
                {
                    continue;
                }

                foreach (var file in files)
                {
                    if (token.IsCancellationRequested)
                    {
                        capped = true;
                        break;
                    }

                    if (AudioExtensions.Contains(Path.GetExtension(file)))
                    {
                        count++;
                        if (count >= MaxSampleAudioCount)
                        {
                            capped = true;
                            return (count, capped);
                        }
                    }
                }

                if (capped)
                    break;

                IEnumerable<string> subdirs;
                try
                {
                    subdirs = Directory.EnumerateDirectories(dir);
                }
                catch
                {
                    continue;
                }

                foreach (var subdir in subdirs)
                {
                    var name = Path.GetFileName(subdir);
                    if (!string.IsNullOrEmpty(name) && !name.StartsWith('.'))
                        pending.Push(subdir);
                }
            }

            return (count, capped);
        }, CancellationToken.None);
    }

    private static bool CanReadDirectory(string path)
    {
        try
        {
            using var enumerator = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
            _ = enumerator.MoveNext();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool CanWriteDirectory(string path)
    {
        var probeFile = Path.Combine(path, $".musichoarder-write-probe-{Guid.NewGuid():N}");
        try
        {
            using (var stream = new FileStream(probeFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.WriteByte(0);
            }

            File.Delete(probeFile);
            return true;
        }
        catch
        {
            try { if (File.Exists(probeFile)) File.Delete(probeFile); } catch { /* ignore cleanup failure */ }
            return false;
        }
    }

    private static long? TryGetAvailableFreeSpace(string path)
    {
        try
        {
            var drive = new DriveInfo(path);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool HasReadableSubdirectory(string dir, IReadOnlyList<string> allowedRoots)
    {
        try
        {
            foreach (var child in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(child);
                if (!string.IsNullOrEmpty(name) && !name.StartsWith('.') && LibraryPathValidator.IsWithinAllowedRoots(child, allowedRoots))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static string PickInitialBrowsePath(MusicEnricherOptions opts, IReadOnlyList<string> allowedRoots)
    {
        if (allowedRoots.Count > 0)
        {
            foreach (var root in allowedRoots)
                if (Directory.Exists(root))
                    return root;
            return allowedRoots[0];
        }

        if (!string.IsNullOrWhiteSpace(opts.SourceDirectory) && LibraryPathValidator.IsSafeAbsolutePath(opts.SourceDirectory))
        {
            var parent = Path.GetDirectoryName(opts.SourceDirectory);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                return parent;
            if (Directory.Exists(opts.SourceDirectory))
                return opts.SourceDirectory;
        }

        return Path.GetPathRoot(Environment.CurrentDirectory) ?? "/";
    }

    private static string? ComputeParentPath(string currentPath, IReadOnlyList<string> allowedRoots)
    {
        var parent = Path.GetDirectoryName(currentPath);
        if (string.IsNullOrEmpty(parent) || string.Equals(parent, currentPath, StringComparison.Ordinal))
            return null;
        if (!LibraryPathValidator.IsWithinAllowedRoots(parent, allowedRoots))
            return null;
        return parent;
    }

    private static List<DirectoryBreadcrumbView> BuildBreadcrumbs(string currentPath, IReadOnlyList<string> allowedRoots)
    {
        var crumbs = new List<DirectoryBreadcrumbView>();
        var cursor = currentPath;
        while (!string.IsNullOrEmpty(cursor))
        {
            if (!LibraryPathValidator.IsWithinAllowedRoots(cursor, allowedRoots))
                break;

            var name = Path.GetFileName(cursor);
            crumbs.Add(new DirectoryBreadcrumbView(string.IsNullOrEmpty(name) ? cursor : name, cursor));
            var parent = Path.GetDirectoryName(cursor);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, cursor, StringComparison.Ordinal))
                break;
            cursor = parent;
        }

        crumbs.Reverse();
        return crumbs;
    }

    private static List<string> NormalizeAllowedRoots(string[]? roots)
    {
        if (roots is null || roots.Length == 0)
            return [];
        return [.. roots
            .Where(r => !string.IsNullOrWhiteSpace(r) && LibraryPathValidator.IsSafeAbsolutePath(r))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.Ordinal)];
    }
}

public sealed record DirectoryEntryView(string Name, string Path, bool HasChildren);
public sealed record DirectoryBreadcrumbView(string Label, string Path);
public sealed record DirectoryBrowseResponse(
    string CurrentPath,
    string? ParentPath,
    IReadOnlyList<DirectoryBreadcrumbView> Breadcrumbs,
    IReadOnlyList<DirectoryEntryView> Entries,
    IReadOnlyList<string> AllowedRoots);

public sealed record LibraryPathBrowseResult(DirectoryBrowseResponse? Response, string? Error)
{
    public static LibraryPathBrowseResult Ok(DirectoryBrowseResponse response) => new(response, null);
    public static LibraryPathBrowseResult Fail(string error) => new(null, error);
}

public sealed record LibraryPathsPreflightRequest(
    string? SourceDirectory = null,
    string? DestinationDirectory = null,
    string? DownloadDirectory = null);

public sealed record PathPreflightView(
    string Path,
    bool Exists,
    bool Readable,
    bool Writable,
    int? SampleAudioCount,
    bool SampleAudioCountCapped,
    long? FreeSpaceBytes,
    string? Error);

public sealed record ActivePathJobsView(bool ScanRunning, bool BuildRunning)
{
    public bool AnyBlocking => ScanRunning || BuildRunning;
}

public sealed record LibraryPathsPreflightResponse(
    PathPreflightView Source,
    PathPreflightView Destination,
    PathPreflightView Download,
    string? OverlapError,
    ActivePathJobsView ActiveJobs);
