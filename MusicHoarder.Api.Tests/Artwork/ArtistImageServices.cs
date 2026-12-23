using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Tests.Artwork;

/// <summary>
/// Builds an <see cref="ArtistImageService"/> over a Spotify and a Deezer client, ranked Spotify
/// first and both enabled by <see cref="MusicEnricherOptions.EnableArtistImages"/>, as the default
/// provider modules are. Lives here, not as a second constructor on the service, because DI
/// refuses a type with two public constructors it could satisfy.
/// </summary>
internal static class ArtistImageServices
{
    public static ArtistImageService FromCatalogs(
        MusicHoarderDbContext db,
        IDeezerCatalogService deezer,
        ISpotifyCatalogSearchService spotifyCatalog,
        ISpotifyAppCredentialsProvider spotifyCredentials,
        IKnownArtistIndex knownArtists,
        IArtistImagePrefetcher prefetcher,
        IOptions<MusicEnricherOptions> options) =>
        new(
            db,
            [
                new SpotifyArtistImageProvider(spotifyCatalog, spotifyCredentials),
                new DeezerArtistImageProvider(deezer),
            ],
            knownArtists,
            prefetcher,
            options,
            new StaticProviderRegistry()
                .Register(ProviderModuleIds.ArtistImageSpotify, ProviderCategory.ArtistImage, 100, options.Value.EnableArtistImages)
                .Register(ProviderModuleIds.ArtistImageDeezer, ProviderCategory.ArtistImage, 200, options.Value.EnableArtistImages),
            new EveryArtistName(),
            NullLogger<ArtistImageService>.Instance);
}

/// <summary>A caller who has every artist, for tests that are not about whose artists they are.</summary>
internal sealed class EveryArtistName : ICallerArtistNames
{
    public Task<IReadOnlySet<string>> FilterAsync(IReadOnlyCollection<string> normalizedNames, CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<string>>(normalizedNames.ToHashSet(StringComparer.Ordinal));
}
