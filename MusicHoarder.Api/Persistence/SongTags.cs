namespace MusicHoarder.Api.Persistence;

/// <summary>
/// The tags an append-only listening row (<see cref="ListeningEvent"/>, <see cref="SongSkip"/>)
/// copies from its song at write time, clipped to <see cref="MaxTextLength"/>.
/// </summary>
public sealed record SongTags(
    string Title, string? Artist, string? AlbumArtist, string? Album, string? Genre, int? DurationSeconds)
{
    public const int MaxTextLength = 512;

    public static SongTags Of(SongMetadata song) => Of(
        song.Title, song.FileName, song.Artist, song.AlbumArtist, song.Album, song.Genre, song.DurationSeconds);

    public static SongTags Of(
        string? title, string? fileName, string? artist, string? albumArtist, string? album, string? genre,
        int? durationSeconds) => new(
        Clip(title) ?? Clip(fileName) ?? string.Empty,
        Clip(artist),
        Clip(albumArtist),
        Clip(album),
        Clip(genre),
        durationSeconds);

    private static string? Clip(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Length <= MaxTextLength ? value : value[..MaxTextLength];
}
