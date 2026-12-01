using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Artwork;

public sealed class DeezerCoverArtProvider(
    IDeezerCatalogService deezer,
    CoverImageDownloader downloader) : ICoverArtProvider
{
    public string ModuleId => ProviderModuleIds.CoverDeezer;
    public string Source => "deezer";

    public bool CanHandle(ExternalCoverArtQuery query) => !string.IsNullOrWhiteSpace(query.Album);

    public async Task<FetchedCoverArt?> FetchAsync(ExternalCoverArtQuery query, CancellationToken ct = default)
    {
        var candidates = await deezer.SearchAlbumCandidatesAsync(query.AlbumArtist ?? "", query.Album!, ct);
        var albumId = candidates
            .FirstOrDefault(c => ArtworkMatchVerifier.IsAlbumMatch(query.AlbumArtist, query.Album, c.ArtistName, c.Title))
            ?.Id;
        if (albumId is null)
            return null;

        var album = await deezer.GetAlbumAsync(albumId, ct);
        if (string.IsNullOrWhiteSpace(album?.CoverUrl))
            return null;

        return await downloader.DownloadAsync(album.CoverUrl, Source, ct);
    }
}
