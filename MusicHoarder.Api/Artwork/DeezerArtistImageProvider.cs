using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Artwork;

public sealed class DeezerArtistImageProvider(IDeezerCatalogService deezer) : IArtistImageProvider
{
    public string ModuleId => ProviderModuleIds.ArtistImageDeezer;
    public string Source => "deezer";

    public async Task<ArtistImageCandidate?> FetchAsync(string artistName, CancellationToken ct = default)
    {
        var candidates = await deezer.SearchArtistCandidatesAsync(artistName, ct);
        var hit = candidates.FirstOrDefault(c =>
            ArtworkMatchVerifier.IsArtistMatch(artistName, c.Name) && !string.IsNullOrWhiteSpace(c.PictureUrl));
        return hit is null
            ? null
            : new ArtistImageCandidate(hit.PictureUrl!, hit.PictureUrlLarge ?? hit.PictureUrl, Source);
    }
}
