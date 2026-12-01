namespace MusicHoarder.Api.Download;

/// <summary>
/// A finished download waits under a hidden name beside the path it is going to, and takes that path
/// in one rename only after the wishlist item that claims it is saved. The scanner skips dot-files, so
/// a scan that finds the file always finds the item too, and the song is created already linked to it:
/// a track fetched for a collection is never, even briefly, a song with no origin.
/// </summary>
public static class DownloadPublication
{
    public static string HiddenPathFor(string finalPath)
    {
        var directory = Path.GetDirectoryName(finalPath) ?? string.Empty;
        return Path.Combine(directory, $".{Path.GetFileName(finalPath)}.part").Replace('\\', '/');
    }

    /// <summary>
    /// Moves <paramref name="source"/> to the hidden name for <paramref name="finalPath"/>. A move across
    /// volumes is a copy, so it goes through a temporary name of its own first: the hidden name only
    /// ever holds a whole file.
    /// </summary>
    public static void Park(string source, string finalPath)
    {
        var directory = Path.GetDirectoryName(finalPath)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            File.Move(source, temporary);
            File.Move(temporary, HiddenPathFor(finalPath), overwrite: true);
        }
        catch
        {
            TryDelete(temporary);
            throw;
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
