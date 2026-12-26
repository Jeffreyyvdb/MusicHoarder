using System.IO.Abstractions;
using MusicHoarder.Api.Artwork;

namespace MusicHoarder.Api.Library;

public interface ILibraryDestinationCleaner
{
    void DeleteManagedPathAndPrune(string path, string destinationRoot);

    /// <summary>Removes <paramref name="folder"/> and the folders above it that have no files left but a cover.</summary>
    void PruneFolder(string folder, string destinationRoot);
}

public class LibraryDestinationCleaner(
    IFileSystem fileSystem,
    ILogger<LibraryDestinationCleaner>? logger = null) : ILibraryDestinationCleaner
{
    public void DeleteManagedPathAndPrune(string path, string destinationRoot)
    {
        // Hard guard: this only ever deletes files the library builder *manages* (under the
        // destination root). A path outside it is a source file (the non-destructive invariant) or a
        // bug upstream — never delete it. Without this, a polluted PreviousDestinationPath (e.g. a demo
        // row whose DestinationPath == SourcePath) would delete the source.
        var rootFullPath = RootFullPath(destinationRoot);
        if (!IsUnderRoot(path, rootFullPath))
        {
            logger?.LogWarning(
                "Refusing to delete {Path}: outside the managed destination root {Root}. This path is not library-managed.",
                path, destinationRoot);
            return;
        }

        try
        {
            if (!fileSystem.File.Exists(path)) return;
            fileSystem.File.Delete(path);
        }
        catch (DirectoryNotFoundException)
        {
            // Parent directory already pruned (parallel delete); file is effectively gone.
            return;
        }

        PruneEmptyDirectories(fileSystem.Path.GetDirectoryName(path), rootFullPath);
    }

    public void PruneFolder(string folder, string destinationRoot)
        => PruneEmptyDirectories(folder, RootFullPath(destinationRoot));

    private void PruneEmptyDirectories(string? current, string rootFullPath)
    {
        // Strictly below the root: the root itself is never pruned, even when it ends up empty.
        while (!string.IsNullOrWhiteSpace(current) && IsUnderRoot(current, rootFullPath))
        {
            if (!fileSystem.Directory.Exists(current))
            {
                break;
            }

            try
            {
                if (fileSystem.Directory.EnumerateDirectories(current).Any())
                {
                    break;
                }

                var files = fileSystem.Directory.EnumerateFiles(current).ToList();
                if (files.Count > 0)
                {
                    // The album-cover pass may have left a cover.* behind in this otherwise-empty
                    // managed folder (e.g. after a track moved albums). Remove that — and only that —
                    // so the folder can be pruned; any other file means the folder is still in use.
                    if (!files.All(IsManagedCoverFile))
                    {
                        break;
                    }

                    foreach (var coverFile in files)
                    {
                        fileSystem.File.Delete(coverFile);
                    }
                }

                fileSystem.Directory.Delete(current);
            }
            catch (DirectoryNotFoundException)
            {
                // Raced with another delete or external change; nothing left to prune on this branch.
                break;
            }
            catch (IOException)
            {
                // Directory not empty (NAS eventual consistency) or transient IO error; stop pruning.
                break;
            }

            current = fileSystem.Path.GetDirectoryName(current);
        }
    }

    private bool IsManagedCoverFile(string path)
    {
        var name = fileSystem.Path.GetFileNameWithoutExtension(path);
        var ext = fileSystem.Path.GetExtension(path);
        return string.Equals(name, "cover", StringComparison.OrdinalIgnoreCase)
            && CoverArtResolver.ImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The root as a full path with no trailing separator, so "/music/library/" and "/music/library" are one folder.</summary>
    private string RootFullPath(string destinationRoot)
        => fileSystem.Path.TrimEndingDirectorySeparator(fileSystem.Path.GetFullPath(destinationRoot));

    /// <summary>
    /// Below the root on a directory boundary: a sibling such as "/music/library-old" shares the
    /// root's name as a prefix but is not inside "/music/library". The root itself is not below it.
    /// </summary>
    private bool IsUnderRoot(string path, string rootFullPath)
    {
        var fullPath = fileSystem.Path.GetFullPath(path);
        var prefix = fileSystem.Path.EndsInDirectorySeparator(rootFullPath)
            ? rootFullPath
            : rootFullPath + fileSystem.Path.DirectorySeparatorChar;
        return fullPath.StartsWith(prefix, StringComparison.Ordinal);
    }
}
