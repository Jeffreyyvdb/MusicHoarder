using MusicHoarder.Api.AppleMusic;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Artwork;

public sealed class AppleMusicCoverArtProvider(
    IAppleMusicCatalogService appleMusic,
    CoverImageDownloader downloader) : ICoverArtProvider
{
    public string ModuleId => ProviderModuleIds.CoverAppleMusic;
    public string Source => "itunes";

    public bool CanHandle(ExternalCoverArtQuery query) => !string.IsNullOrWhiteSpace(query.Album);

    public async Task<FetchedCoverArt?> FetchAsync(ExternalCoverArtQuery query, CancellationToken ct = default)
    {
        var candidates = await appleMusic.SearchAlbumCandidatesAsync(query.AlbumArtist ?? "", query.Album!, ct);
        var collectionId = candidates
            .FirstOrDefault(c => ArtworkMatchVerifier.IsAlbumMatch(query.AlbumArtist, query.Album, c.ArtistName, c.CollectionName))
            ?.CollectionId;
        if (collectionId is null)
            return null;

        var album = await appleMusic.GetAlbumAsync(collectionId, ct);
        if (string.IsNullOrWhiteSpace(album?.ArtworkUrl))
            return null;

        var upgraded = UpgradeItunesArtworkUrl(album.ArtworkUrl);
        var cover = await downloader.DownloadAsync(upgraded, Source, ct);
        if (cover is null && !string.Equals(upgraded, album.ArtworkUrl, StringComparison.Ordinal))
            cover = await downloader.DownloadAsync(album.ArtworkUrl, Source, ct);
        return cover;
    }

    /// <summary>
    /// iTunes search returns 100x100 thumbnails, but the same CDN path serves the full-resolution
    /// original when the size segment is rewritten.
    /// </summary>
    internal static string UpgradeItunesArtworkUrl(string url)
        => url.Contains("100x100bb.", StringComparison.Ordinal)
            ? url.Replace("100x100bb.", "3000x3000bb.", StringComparison.Ordinal)
            : url;
}
