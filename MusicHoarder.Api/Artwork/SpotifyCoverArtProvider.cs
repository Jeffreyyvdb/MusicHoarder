using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Artwork;

public sealed class SpotifyCoverArtProvider(
    ISpotifyCatalogSearchService spotifyCatalog,
    ISpotifyAppCredentialsProvider spotifyCredentials,
    CoverImageDownloader downloader) : ICoverArtProvider
{
    public string ModuleId => ProviderModuleIds.CoverSpotify;
    public string Source => "spotify";

    public bool CanHandle(ExternalCoverArtQuery query) =>
        !string.IsNullOrWhiteSpace(query.SpotifyAlbumId)
        || !string.IsNullOrWhiteSpace(query.SpotifyTrackId)
        || !string.IsNullOrWhiteSpace(query.Album);

    public async Task<FetchedCoverArt?> FetchAsync(ExternalCoverArtQuery query, CancellationToken ct = default)
    {
        var (clientId, clientSecret) = await spotifyCredentials.ResolveAsync(ct);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            return null;

        return await FetchWithCredentialsAsync(clientId, clientSecret, query, ct);
    }

    internal async Task<FetchedCoverArt?> FetchWithCredentialsAsync(
        string clientId, string clientSecret, ExternalCoverArtQuery query, CancellationToken ct)
    {
        // ID-first: the enrichment match's track/album id points at the official album image, no
        // search ambiguity involved. Text search is the last resort and must pass verification.
        var albumId = query.SpotifyAlbumId;
        if (string.IsNullOrWhiteSpace(albumId) && !string.IsNullOrWhiteSpace(query.SpotifyTrackId))
            albumId = await spotifyCatalog.GetTrackAlbumIdAsync(clientId, clientSecret, query.SpotifyTrackId, ct);

        if (string.IsNullOrWhiteSpace(albumId) && !string.IsNullOrWhiteSpace(query.Album))
        {
            var candidates = await spotifyCatalog.SearchAlbumCandidatesAsync(clientId, clientSecret, query.AlbumArtist ?? "", query.Album, ct);
            albumId = candidates
                .FirstOrDefault(c => ArtworkMatchVerifier.IsAlbumMatch(query.AlbumArtist, query.Album, c.Artist, c.Name))
                ?.Id;
        }

        if (string.IsNullOrWhiteSpace(albumId))
            return null;

        var album = await spotifyCatalog.GetAlbumAsync(clientId, clientSecret, albumId, ct);
        if (string.IsNullOrWhiteSpace(album?.ImageUrl))
            return null;

        return await downloader.DownloadAsync(album.ImageUrl, Source, ct);
    }
}
