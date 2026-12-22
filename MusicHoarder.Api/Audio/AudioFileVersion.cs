namespace MusicHoarder.Api.Audio;

/// <summary>One version of a file on disk: rewriting or re-tagging it makes another.</summary>
public readonly record struct AudioFileVersion(string Path, long Length, long LastWriteTicks)
{
    /// <summary>The version on disk now. Throws <see cref="FileNotFoundException"/> when there is none.</summary>
    public static AudioFileVersion Of(string path)
    {
        var info = new FileInfo(path);
        return new AudioFileVersion(path, info.Length, info.LastWriteTimeUtc.Ticks);
    }
}
