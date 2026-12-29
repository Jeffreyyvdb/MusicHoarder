using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

/// <summary>
/// Which song has which path in the destination, for giving every track a path no other track has.
/// Paths are compared without case, because the library often sits on a share that ignores it.
/// </summary>
internal sealed class LibraryFileNames(IDestinationPathResolver resolver, LibraryPathTemplate template)
{
    // More than one song on a path: copies of one track, or rows from before the builder guarded against it.
    private readonly Dictionary<string, HashSet<(int SongId, string? Track)>> _takenBy = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="track">See <see cref="TrackAt"/>. Null when no other song may share the path.</param>
    public void Take(string path, int songId, string? track = null)
    {
        if (!_takenBy.TryGetValue(path, out var by))
            _takenBy[path] = by = [];
        by.Add((songId, track));
    }

    public void Release(string path, int songId)
    {
        if (_takenBy.TryGetValue(path, out var by) && by.RemoveWhere(x => x.SongId == songId) > 0 && by.Count == 0)
            _takenBy.Remove(path);
    }

    public bool IsTaken(string path) => _takenBy.ContainsKey(path);

    /// <summary>Whether no song has the path but this one and copies of its track.</summary>
    public bool IsFree(string path, int songId, string? track = null)
        => !_takenBy.TryGetValue(path, out var by) || by.All(x => x.SongId == songId || (track is not null && x.Track == track));

    /// <summary>
    /// The path the template gives, or, when another track has it, that name with the track number in front
    /// if it is not in there yet, or else with a counter: <c>Intro.flac</c>, <c>02 - Intro.flac</c>, <c>02 - Intro (2).flac</c>.
    /// </summary>
    public string Free(string wanted, SongMetadata song, string? track = null, Func<string, bool>? isUnknownFile = null)
    {
        if (Usable(wanted))
            return wanted;

        var folder = Path.GetDirectoryName(wanted)!;
        var numbered = template.FileNamesTrack
            ? wanted
            : Path.Combine(folder, NumberOf(song) + Path.GetFileName(wanted));
        var path = numbered;
        for (var counter = 2; !Usable(path); counter++)
            path = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(numbered)} ({counter}){Path.GetExtension(numbered)}");
        return path;

        bool Usable(string candidate) => IsFree(candidate, song.Id, track) && isUnknownFile?.Invoke(candidate) != true;
    }

    /// <summary>
    /// Says which track of a folder a song is: its disc, number and title, and the year when the folder does
    /// not name it, and the album when artist and album share one name, since two albums can then share the folder.
    /// A track without a number is also told apart by its artist when the file name has it. Songs that agree
    /// are copies of one track.
    /// </summary>
    public string TrackAt(string path, SongMetadata song, int? year)
    {
        var album = template.FoldersJoinArtistAndAlbum ? AlbumGroupKey.For(song) : null;
        var artist = template.FileNamesArtist && (song.IsUnreleased || song.TrackNumber is not > 0) ? song.Artist?.Trim() : null;
        return $"{Path.GetDirectoryName(path)}/{Path.GetFileName(resolver.ResolvePath(song))}|{(template.FoldersNameYear ? null : year)}|{album?.ArtistKey}|{album?.AlbumKey}|{artist}"
            .ToUpperInvariant();
    }

    /// <summary>The number the default template puts in front of a title, with its separator, or nothing.</summary>
    private string NumberOf(SongMetadata song)
    {
        var numbered = Path.GetFileName(resolver.ResolvePath(song));
        var plain = Path.GetFileName(resolver.ResolvePath(song, null, TitleOnly));
        return numbered.EndsWith(plain, StringComparison.Ordinal) ? numbered[..^plain.Length] : string.Empty;
    }

    private static readonly LibraryPathTemplate TitleOnly = LibraryPathTemplate.Parse("{albumartist}/{album}/{title}");
}
