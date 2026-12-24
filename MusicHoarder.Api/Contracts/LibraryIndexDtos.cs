namespace MusicHoarder.Api.Contracts;

/// <summary>
/// One genre entry returned by <c>GET /api/genres</c>, aggregated over the caller's visible rows
/// after splitting multi-value ';'-joined genre tags.
/// </summary>
public sealed record GenreIndexItemDto
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public required int AlbumCount { get; init; }
    public required int TrackCount { get; init; }
    public required long ByteSize { get; init; }
    public required int DurationSeconds { get; init; }
    public int? CoverSongId { get; init; }
    public required string CoverArtist { get; init; }
    public required string CoverTitle { get; init; }
}

/// <summary>
/// One release-decade entry returned by <c>GET /api/decades</c>, including the Unknown bucket
/// (<see cref="StartYear"/> is <c>null</c>) for tracks without a year.
/// </summary>
public sealed record DecadeIndexItemDto
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public int? StartYear { get; init; }
    public required int AlbumCount { get; init; }
    public required int TrackCount { get; init; }
    public required long ByteSize { get; init; }
    public required int DurationSeconds { get; init; }
    public int? CoverSongId { get; init; }
    public required string CoverArtist { get; init; }
    public required string CoverTitle { get; init; }
}
