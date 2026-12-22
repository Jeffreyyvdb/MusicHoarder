using MusicHoarder.Api.Logging;

namespace MusicHoarder.Api.Audio;

/// <summary>Finds the directory <see cref="CachedPcmDecoder"/> keeps its files in.</summary>
internal static class StreamCacheDirectory
{
    private const string FilePattern = "mh-*.pcm";

    public static string NewFile(string directory) => Path.Combine(directory, $"mh-{Guid.NewGuid():N}.pcm");

    /// <summary><paramref name="configured"/>, else <c>/var/tmp</c>, else the temp directory.</summary>
    public static string[] Candidates(string configured) => OperatingSystem.IsWindows()
        ? [configured, Path.Combine(Path.GetTempPath(), "musichoarder-stream-cache")]
        : [configured, "/var/tmp/musichoarder-stream-cache", Path.Combine(Path.GetTempPath(), "musichoarder-stream-cache")];

    /// <summary>
    /// The first of <paramref name="candidates"/> that is writable and really on disk, emptied of what a
    /// killed process left there. Null when there is none. A directory in memory (tmpfs, which <c>/tmp</c> often is) is passed over: decoded songs are
    /// tens of megabytes each and would count against the container's memory limit.
    /// </summary>
    public static string? Prepare(string[] candidates, ILogger logger)
    {
        foreach (var candidate in candidates.Where(c => !string.IsNullOrWhiteSpace(c)))
        {
            try
            {
                var directory = Directory.CreateDirectory(candidate).FullName;
                if (IsInMemory(directory))
                {
                    logger.LogWarning("Not caching decoded audio in {Directory}: it is in memory", LogSanitizer.ForLog(directory));
                    continue;
                }
                File.Create(NewFile(directory), 1, FileOptions.DeleteOnClose).Dispose();
                DeleteLeftovers(directory);
                return directory;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Cannot cache decoded audio in {Directory}", LogSanitizer.ForLog(candidate));
            }
        }
        return null;
    }

    private static bool IsInMemory(string directory) =>
        !OperatingSystem.IsWindows() && new DriveInfo(directory).DriveFormat is "tmpfs" or "ramfs";

    /// <summary>
    /// Another live process may share the directory (two dev servers). On Unix it keeps reading a file
    /// deleted here through its open handle; on Windows the delete fails and the file stays.
    /// </summary>
    private static void DeleteLeftovers(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, FilePattern))
        {
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
