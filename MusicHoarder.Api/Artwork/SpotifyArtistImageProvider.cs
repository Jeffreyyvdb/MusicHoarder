using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Artwork;

public sealed class SpotifyArtistImageProvider(
    ISpotifyCatalogSearchService spotifyCatalog,
    ISpotifyAppCredentialsProvider spotifyCredentials) : IArtistImageProvider
{
    public string ModuleId => ProviderModuleIds.ArtistImageSpotify;
    public string Source => "spotify";

    public async Task<ArtistImageCandidate?> FetchAsync(string artistName, CancellationToken ct = default)
    {
        var (clientId, clientSecret) = await spotifyCredentials.ResolveAsync(ct);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            return null;

        var candidates = await spotifyCatalog.SearchArtistCandidatesAsync(clientId, clientSecret, artistName, ct);
        var hit = candidates.FirstOrDefault(c =>
            ArtworkMatchVerifier.IsArtistMatch(artistName, c.Name) && !string.IsNullOrWhiteSpace(c.ImageUrl));
        return hit is null
            ? null
            : new ArtistImageCandidate(hit.ImageUrl!, hit.ImageUrlLarge ?? hit.ImageUrl, Source);
    }
}
