namespace MusicHoarder.Api.Contracts;

public record UpdateSongMetadataRequest(
    string? Title = null,
    string? Artist = null,
    string? AlbumArtist = null,
    string? Album = null,
    int? Year = null,
    int? TrackNumber = null,
    int? DiscNumber = null,
    string? Genre = null,
    bool ClearYear = false,
    bool ClearTrackNumber = false,
    bool ClearDiscNumber = false);
