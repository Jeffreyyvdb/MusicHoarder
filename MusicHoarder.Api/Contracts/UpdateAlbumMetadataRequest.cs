namespace MusicHoarder.Api.Contracts;

public record UpdateAlbumMetadataRequest(
    IReadOnlyList<int> SongIds,
    string? Artist = null,
    string? AlbumArtist = null,
    string? Album = null,
    int? Year = null,
    string? Genre = null,
    bool ClearYear = false);
