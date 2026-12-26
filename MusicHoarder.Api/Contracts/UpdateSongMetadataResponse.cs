using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Contracts;

/// <summary>
/// Song metadata response returned by single-song (<c>PATCH /songs/{id}/metadata</c>) and
/// bulk-album (<c>PATCH /api/albums/metadata</c>) manual metadata edit endpoints.
/// </summary>
public sealed record UpdateSongMetadataResponse(
    int Id,
    string FileName,
    string? Title,
    string? Artist,
    string? AlbumArtist,
    string? Album,
    int? Year,
    int? TrackNumber,
    int? DiscNumber,
    int? TotalDiscs,
    string? Genre,
    string? Composer,
    string? Label,
    string? CatalogNumber,
    string? ReleaseDate,
    string? ArtistSort,
    string? AlbumArtistSort,
    bool IsCompilation,
    EnrichmentStatus EnrichmentStatus,
    LibraryBuildStatus LibraryBuildStatus,
    bool IsManuallyApproved,
    DateTime? ManuallyApprovedAtUtc,
    bool HasCoverArt,
    string? CoverVersion)
{
    public static UpdateSongMetadataResponse FromSong(SongMetadata song) => new(
        Id: song.Id,
        FileName: song.FileName,
        Title: song.Title,
        Artist: song.Artist,
        AlbumArtist: song.AlbumArtist,
        Album: song.Album,
        Year: song.Year,
        TrackNumber: song.TrackNumber,
        DiscNumber: song.DiscNumber,
        TotalDiscs: song.TotalDiscs,
        Genre: song.Genre,
        Composer: song.Composer,
        Label: song.Label,
        CatalogNumber: song.CatalogNumber,
        ReleaseDate: song.ReleaseDate,
        ArtistSort: song.ArtistSort,
        AlbumArtistSort: song.AlbumArtistSort,
        IsCompilation: song.IsCompilation,
        EnrichmentStatus: song.EnrichmentStatus,
        LibraryBuildStatus: song.LibraryBuildStatus,
        IsManuallyApproved: song.IsManuallyApproved,
        ManuallyApprovedAtUtc: song.ManuallyApprovedAtUtc,
        HasCoverArt: song.HasCoverArt,
        CoverVersion: song.HasCoverArt ? CoverVersionStamp.ForSong(song) : null);
}
