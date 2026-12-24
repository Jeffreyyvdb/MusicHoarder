using MusicHoarder.Api.Download;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Assets;

/// <summary>
/// Where the Unused files page may delete: the download folder, the content store and the music video
/// folder. Never the owner's source folder, the library folder or a synced folder, also when one of them
/// lies inside those. Both lists are forward-slash prefixes ending in a slash, as the listing's SQL
/// matches them.
/// </summary>
public sealed record DeletableRoots(string[] Roots, string[] Protected)
{
    public static DeletableRoots From(MusicEnricherOptions options, SyncOptions sync)
    {
        var roots = Prefixes(
            options.DownloadDirectory, options.ResolvedContentStoreDirectory,
            MusicVideoDownloader.ResolveVideoDirectory(options));
        // A folder around a root does not protect it: the root is the more specific of the two.
        var kept = Prefixes(options.SourceDirectory, options.DestinationDirectory, sync.SyncedSourceDirectory)
            .Where(folder => roots.Any(root => folder.StartsWith(root, StringComparison.Ordinal)))
            .ToArray();
        return new DeletableRoots(roots, kept);
    }

    public bool Allows(string path)
    {
        var full = Path.GetFullPath(path).Replace('\\', '/');
        return Roots.Any(root => full.StartsWith(root, StringComparison.Ordinal))
            && !Protected.Any(folder => full.StartsWith(folder, StringComparison.Ordinal));
    }

    private static string[] Prefixes(params string?[] directories) =>
        [.. directories
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => IndexService.NormalizeRootPrefix(Path.GetFullPath(d!)))
            .Distinct(StringComparer.Ordinal)];
}
