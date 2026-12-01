namespace MusicHoarder.Api.Persistence;

/// <summary>Where a skip was pressed. The numbers are stored, so they never move.</summary>
public enum SkipSource
{
    App = 0,
    System = 1,
    Widget = 2,
    Assistant = 3,
}

/// <summary>
/// One manual skip (a person pressing Next), reported by a client. Append-only and immutable like
/// <see cref="ListeningEvent"/>: <see cref="SongId"/> has no foreign key and the tags are copied at
/// write time, so the row outlives whatever happens to the song.
/// </summary>
public class SongSkip
{
    public long Id { get; set; }

    /// <summary>The listener, not the song's owner.</summary>
    public Guid UserId { get; set; }

    /// <summary>The client's own id for this skip; with <see cref="UserId"/> it makes a retry a no-op.</summary>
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
