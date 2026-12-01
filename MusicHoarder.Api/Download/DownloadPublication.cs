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

    /// <summary>Moves <paramref name="source"/> to the hidden name for <paramref name="finalPath"/>.</summary>
    public static void Park(string source, string finalPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        File.Move(source, HiddenPathFor(finalPath), overwrite: true);
    }

    /// <summary>
    /// Renames the parked file to <paramref name="finalPath"/>. A file already there wins: that only
    /// happens in the content store, where the name is the hash, so the bytes are the same.
    /// </summary>
    public static void Publish(string finalPath)
    {
        var hidden = HiddenPathFor(finalPath);
        if (File.Exists(finalPath))
        {
            File.Delete(hidden);
            return;
        }
        File.Move(hidden, finalPath);
    }

    /// <summary>Deletes a parked file that will not be published.</summary>
    public static void Discard(string finalPath)
    {
        try
        {
            File.Delete(HiddenPathFor(finalPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
