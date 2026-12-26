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
    bool ClearDiscNumber = false,
    string? Composer = null,
    string? Label = null,
    string? CatalogNumber = null,
    string? ReleaseDate = null,
    string? ArtistSort = null,
    string? AlbumArtistSort = null,
    bool? IsCompilation = null,
    int? TotalDiscs = null,
    bool ClearTotalDiscs = false);
