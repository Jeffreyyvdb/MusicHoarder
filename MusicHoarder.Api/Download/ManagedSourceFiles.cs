using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Download;

/// <summary>
/// The source files this app downloaded itself and may delete. Anything else is in the read-only source
/// library: a replaced file there stays on disk and is indexed again as a new song.
/// </summary>
public static class ManagedSourceFiles
{
    public static bool Contains(string sourcePath, MusicEnricherOptions enricher, SlskdOptions slskd)
    {
        var normalized = sourcePath.Replace('\\', '/');
        return new[] { enricher.DownloadDirectory, slskd.DownloadsDirectory }.Any(root =>
            !string.IsNullOrWhiteSpace(root)
            && normalized.StartsWith(root.Replace('\\', '/').TrimEnd('/') + "/", StringComparison.Ordinal));
    }
}
