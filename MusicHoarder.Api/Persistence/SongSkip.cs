namespace MusicHoarder.Api.Persistence;

public enum SkipSource
{
    App = 0,
    System = 1,
    Widget = 2,
    Assistant = 3,
}

public class SongSkip
{
    public long Id { get; set; }

    public Guid UserId { get; set; }

    public Guid ClientId { get; set; }

    public int SongId { get; set; }

    public DateTime SkippedAtUtc { get; set; }

    public double? PositionSeconds { get; set; }

    public SkipSource Source { get; set; }

    public required string Title { get; set; }
    public string? Artist { get; set; }
    public string? AlbumArtist { get; set; }
    public string? Album { get; set; }
    public string? Genre { get; set; }
    public int? DurationSeconds { get; set; }

    public static SongSkip From(
        Guid userId, Guid clientId, int songId, SongTags tags, DateTime skippedAtUtc, double? positionSeconds,
        SkipSource source) => new()
        {
            UserId = userId,
            ClientId = clientId,
            SongId = songId,
            SkippedAtUtc = skippedAtUtc,
            PositionSeconds = positionSeconds,
            Source = source,
            Title = tags.Title,
            Artist = tags.Artist,
            AlbumArtist = tags.AlbumArtist,
            Album = tags.Album,
            Genre = tags.Genre,
            DurationSeconds = tags.DurationSeconds,
        };
}
