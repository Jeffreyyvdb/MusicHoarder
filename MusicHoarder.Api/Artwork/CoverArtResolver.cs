using System.IO.Abstractions;

namespace MusicHoarder.Api.Artwork;

/// <summary>
/// A resolved album cover. Exactly one of <see cref="FilePath"/> (a local image file on disk) or
/// <see cref="Bytes"/> (an embedded picture extracted into memory) is populated.
/// </summary>
public sealed record ResolvedCover
{
    public string? FilePath { get; init; }
    public byte[]? Bytes { get; init; }
    public required string ContentType { get; init; }
}

/// <summary>
/// Result of probing a directory for a <c>cover/folder/front.*</c> image in a single filesystem call.
/// </summary>
public enum FolderCoverState
{
    /// <summary>The directory does not exist or could not be read.</summary>
    NotFound,
    /// <summary>The directory exists but contains no matching cover image.</summary>
    MissingCover,
    /// <summary>The directory exists and contains a matching cover image.</summary>
    HasCover,
}

public interface ICoverArtResolver
{
    /// <summary>
    /// Resolves cover art for an audio file in Navidrome's album priority order: a local
    /// <c>cover/folder/front.*</c> image in the file's directory first, then the embedded picture.
    /// Returns <c>null</c> when neither exists.
    /// </summary>
    ResolvedCover? Resolve(string audioFilePath);

    /// <summary>
    /// Resolves only a sibling <c>cover/folder/front.*</c> image without opening the audio file
    /// via TagLib. Used to check the thumbnail cache before paying for embedded-art extraction.
    /// </summary>
    ResolvedCover? ResolveFolderCover(string audioFilePath) => null;

    /// <summary>
    /// Resolves only the embedded picture from <paramref name="audioFilePath"/> via TagLib,
    /// without scanning the directory for folder art. Used after <see cref="ResolveFolderCover"/>
    /// already returned <c>null</c> to avoid enumerating the directory twice.
    /// </summary>
    ResolvedCover? ResolveEmbeddedCover(string audioFilePath) => Resolve(audioFilePath);

    /// <summary>
    /// True only when the file and its directory were both read and neither holds a cover. A missing
    /// or unreadable one gives <c>false</c>: a storage mount that is away says nothing about covers.
    /// </summary>
    bool HasNoCover(string audioFilePath) => false;

    /// <summary>True when <paramref name="directory"/> contains a <c>cover/folder/front.*</c> image.</summary>
    bool DirectoryHasCoverImage(string? directory);

    /// <summary>
    /// Probes <paramref name="directory"/> in a single filesystem enumeration to distinguish a
    /// missing/inaccessible directory from an existing directory with or without a cover image.
    /// </summary>
    FolderCoverState ProbeDirectoryCover(string? directory)
        => DirectoryHasCoverImage(directory) ? FolderCoverState.HasCover : FolderCoverState.MissingCover;
}

public class CoverArtResolver(IFileSystem fileSystem, IEmbeddedPictureReader embeddedReader) : ICoverArtResolver
{
    // Navidrome's default album cover-art priority: local image files first (these names, in order),
    // then the embedded picture. Matched case-insensitively.
    private static readonly string[] CoverBaseNames = ["cover", "folder", "front"];
    // Internal so the storage breakdown classifies covers by the same set.
    internal static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp"];

    public ResolvedCover? ResolveFolderCover(string audioFilePath)
    {
        var directory = fileSystem.Path.GetDirectoryName(audioFilePath);
        var folderImage = FindCoverImage(directory);
        if (folderImage is null)
            return null;

        return new ResolvedCover
        {
            FilePath = folderImage,
            ContentType = ContentTypeForExtension(fileSystem.Path.GetExtension(folderImage)),
        };
    }

    public ResolvedCover? ResolveEmbeddedCover(string audioFilePath)
    {
        var embedded = embeddedReader.ReadFront(audioFilePath);
        if (embedded is not null)
        {
            // The content type comes from the picture's bytes, never from the tag's mime string.
            // A picture that is not a known raster format is not served.
            var contentType = SniffImageMime(embedded.Data);
            if (contentType is not null)
            {
                return new ResolvedCover
                {
                    Bytes = embedded.Data,
                    ContentType = contentType,
                };
            }
        }

        return null;
    }

    public ResolvedCover? Resolve(string audioFilePath) =>
        ResolveFolderCover(audioFilePath) ?? ResolveEmbeddedCover(audioFilePath);

    public bool HasNoCover(string audioFilePath) =>
        ProbeDirectoryCover(fileSystem.Path.GetDirectoryName(audioFilePath)) == FolderCoverState.MissingCover
        && embeddedReader.HasNoPicture(audioFilePath);

    public bool DirectoryHasCoverImage(string? directory) => FindCoverImage(directory) is not null;

    public FolderCoverState ProbeDirectoryCover(string? directory) => ProbeCoverImage(directory).State;

    private string? FindCoverImage(string? directory) => ProbeCoverImage(directory).Match;

    private (FolderCoverState State, string? Match) ProbeCoverImage(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return (FolderCoverState.NotFound, null);
        }

        // List the directory once into a case-insensitive name lookup, then probe by priority —
        // case-insensitive matching covers "Cover.JPG", "Folder.png", etc. the way Navidrome does.
        // Skip a leading Directory.Exists check and catch DirectoryNotFoundException so each probe
        // executes a single filesystem syscall.
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var path in fileSystem.Directory.EnumerateFiles(directory))
            {
                byName.TryAdd(fileSystem.Path.GetFileName(path), path);
            }
        }
        catch (DirectoryNotFoundException)
        {
            return (FolderCoverState.NotFound, null);
        }
        catch (IOException)
        {
            return (FolderCoverState.NotFound, null);
        }
        catch (UnauthorizedAccessException)
        {
            return (FolderCoverState.NotFound, null);
        }

        foreach (var baseName in CoverBaseNames)
        {
            foreach (var ext in ImageExtensions)
            {
                if (byName.TryGetValue(baseName + ext, out var match))
                {
                    return (FolderCoverState.HasCover, match);
                }
            }
        }

        return (FolderCoverState.MissingCover, null);
    }

    public static string ContentTypeForExtension(string? extension) => extension?.ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        _ => "application/octet-stream",
    };

    /// <summary>Maps a content-type back to the canonical file extension used for the written cover.</summary>
    public static string ExtensionForContentType(string? contentType) => contentType?.ToLowerInvariant() switch
    {
        "image/png" => ".png",
        "image/webp" => ".webp",
        "image/gif" => ".gif",
        "image/bmp" => ".bmp",
        _ => ".jpg",
    };

    internal static string? SniffImageMime(byte[] data)
    {
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (data.Length >= 4 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
        {
            return "image/png";
        }

        if (data.Length >= 12 && data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
            && data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P')
        {
            return "image/webp";
        }

        if (data.Length >= 6 && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F')
        {
            return "image/gif";
        }

        if (data.Length >= 2 && data[0] == (byte)'B' && data[1] == (byte)'M')
        {
            return "image/bmp";
        }

        return null;
    }
}
