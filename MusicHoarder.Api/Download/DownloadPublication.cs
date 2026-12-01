namespace MusicHoarder.Api.Download;

/// <summary>
/// A finished download waits under a hidden name beside the path it is going to, and takes that path
/// in one rename only after the wishlist item that claims it is saved. The scanner skips dot-files, so
/// a scan that finds the file always finds the item too, and the song is created already linked to it:
/// a track fetched for a collection is never, even briefly, a song with no origin.
/// </summary>
public static class DownloadPublication
{
    public const string AnyParkedOrTempPattern = ".*.part*";
    public const string TempSuffix = ".part.tmp";

    public static string HiddenPathFor(string finalPath)
    {
        var normalized = finalPath.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        var fileName = slash >= 0 ? normalized[(slash + 1)..] : normalized;
        return slash >= 0 ? $"{normalized[..(slash + 1)]}.{fileName}.part" : $".{fileName}.part";
    }

    /// <summary>
    /// Inverse of <see cref="HiddenPathFor"/>: returns the final path a parked file belongs to,
    /// or null when <paramref name="hiddenPath"/> is not a parked name.
    /// </summary>
    public static string? FinalPathFor(string hiddenPath)
    {
        var normalized = hiddenPath.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        var fileName = slash >= 0 ? normalized[(slash + 1)..] : normalized;
        if (!fileName.StartsWith('.') || !fileName.EndsWith(".part", StringComparison.Ordinal) || fileName.Length <= 6)
            return null;
        var finalName = fileName[1..^5];
        return slash >= 0 ? $"{normalized[..(slash + 1)]}{finalName}" : finalName;
    }

    /// <summary>True when <paramref name="path"/> is a temporary file created by <see cref="Park"/>.</summary>
    public static bool IsParkTempFile(string path)
    {
        var fileName = Path.GetFileName(path);
        return fileName.StartsWith('.') && fileName.EndsWith(TempSuffix, StringComparison.Ordinal);
    }

    /// <summary>
    /// Moves <paramref name="source"/> to the hidden name for <paramref name="finalPath"/>. A move across
    /// volumes is a copy, so it goes through a temporary name of its own first: the hidden name only
    /// ever holds a whole file. Stamps the modification time before renaming so recovery's age cutoff
    /// measures when the file was parked rather than the provider's original timestamp.
    /// </summary>
    public static void Park(string source, string finalPath)
    {
        var directory = Path.GetDirectoryName(finalPath)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.part.tmp");
        try
        {
            File.Move(source, temporary);
            TouchNow(temporary);
            File.Move(temporary, HiddenPathFor(finalPath), overwrite: true);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    /// <summary>
    /// Best-effort refresh of <paramref name="path"/>'s last-write time to now so recovery's
    /// abandonment sweep does not mistake a freshly downloaded or parked file with an old upstream
    /// timestamp for an abandoned leftover.
    /// </summary>
    public static void TouchNow(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Renames the parked file to <paramref name="finalPath"/>. A file already there wins: in the content
    /// store the name is the hash, so the bytes are the same, and anywhere else it was this same file,
    /// published by another process (a deploy runs the old and the new API side by side for a while).
    /// </summary>
    public static void Publish(string finalPath)
    {
        if (File.Exists(finalPath))
        {
            Discard(finalPath);
            return;
        }
        try
        {
            File.Move(HiddenPathFor(finalPath), finalPath);
        }
        catch (IOException) when (File.Exists(finalPath))
        {
            Discard(finalPath);
        }
    }

    /// <summary>Deletes a parked file that will not be published.</summary>
    public static void Discard(string finalPath) => TryDelete(HiddenPathFor(finalPath));

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
