using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

/// <summary>
/// Made-up tracks that show what a <see cref="LibraryPathTemplate"/> does: an album with two tracks of one
/// title, an album with two discs, and a track with no number on an album with no year.
/// </summary>
public static class LibraryPathSamples
{
    private static readonly SongMetadata[] Songs =
    [
        Song(1, "The Lanterns", "Night Signals", 2024, "Night Drive", 1),
        Song(2, "The Lanterns", "Night Signals", 2024, "Interlude", 2),
        Song(3, "The Lanterns", "Night Signals", 2024, "Interlude", 4),
        Song(4, "The Lanterns", "Live at Home", 2025, "Daylight", 1, disc: 2),
        Song(5, "Mara Vale", "Demos", null, "Paper Boats", null),
    ];

    /// <returns>Paths below <paramref name="destination"/>, in the order a file browser lists them.</returns>
    public static IReadOnlyList<string> Render(LibraryPathTemplate template, IDestinationPathResolver resolver, string destination)
    {
        var names = new LibraryFileNames(resolver, template);
        var paths = new List<string>();
        foreach (var song in Songs)
        {
            var path = names.Free(resolver.ResolvePath(song, null, template), song);
            names.Take(path, song.Id);
            paths.Add(Path.GetRelativePath(destination, path).Replace('\\', '/'));
        }
        return [.. paths.Order(StringComparer.OrdinalIgnoreCase)];
    }

    private static SongMetadata Song(int id, string artist, string album, int? year, string title, int? track, int? disc = null) => new()
    {
        Id = id,
        SourcePath = string.Empty,
        FileSizeBytes = 0,
        IndexedAtUtc = default,
        LastModifiedUtc = default,
        FileName = title,
        Extension = ".flac",
        Artist = artist,
        AlbumArtist = artist,
        Album = album,
        Year = year,
        Title = title,
        TrackNumber = track,
        DiscNumber = disc,
        TotalDiscs = disc,
    };
}
