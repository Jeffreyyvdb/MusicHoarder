using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.AppleMusic;
using MusicHoarder.Api.CoverArtArchive;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Artwork;

/// <summary>
/// The identifiers an album folder offers for external cover lookup. <see cref="SpotifyTrackId"/> is
/// a representative track's matched Spotify id — the album image it belongs to is official art, so
/// it outranks any text search.
/// </summary>
public sealed record ExternalCoverArtQuery(
    string? MusicBrainzReleaseId,
    string? MusicBrainzReleaseGroupId,
    string? AlbumArtist,
    string? Album,
    string? SpotifyTrackId = null,
    string? SpotifyAlbumId = null);

/// <summary>A validated cover image. <see cref="Source"/> ∈ spotify | coverartarchive | deezer | itunes.</summary>
public sealed record FetchedCoverArt(byte[] Bytes, string ContentType, string Source);

/// <summary>
/// <see cref="HadTransientFailure"/> distinguishes "no provider has this cover" (a long NotFound
/// cooldown is fine) from "a provider errored or was rate limited" (retry sooner).
/// <see cref="Skipped"/> indicates the lookup could not run (all providers disabled, or for a
/// targeted lookup the provider is disabled or missing credentials) and should not be recorded as a miss.
/// </summary>
public sealed record ExternalCoverArtFetchResult(
    FetchedCoverArt? Cover,
    bool HadTransientFailure,
    bool Skipped = false);

public interface IExternalCoverArtFetcher
{
    /// <summary>
    /// Walks the enabled <see cref="ICoverArtProvider"/> chain in runtime priority order and returns
    /// the first usable front cover. Never throws (except on cancellation); provider errors fall
    /// through to the next provider and surface as <see cref="ExternalCoverArtFetchResult.HadTransientFailure"/>.
    /// </summary>
    Task<ExternalCoverArtFetchResult> FetchAsync(ExternalCoverArtQuery query, CancellationToken ct = default);

    /// <summary>
    /// Tries Spotify alone (used to upgrade an existing Cover Art Archive cover without falling
    /// back to other providers). Sets <see cref="ExternalCoverArtFetchResult.Skipped"/> when Spotify
    /// covers are disabled or Spotify app credentials are not configured.
    /// </summary>
    Task<ExternalCoverArtFetchResult> FetchSpotifyAsync(ExternalCoverArtQuery query, CancellationToken ct = default);
}

public sealed class ExternalCoverArtFetcher : IExternalCoverArtFetcher
{
    private readonly IReadOnlyList<ICoverArtProvider> _providers;
    private readonly ISpotifyAppCredentialsProvider _spotifyCredentials;
    private readonly IProviderRegistry _providerRegistry;
    private readonly ILogger<ExternalCoverArtFetcher> _logger;

    [ActivatorUtilitiesConstructor]
    public ExternalCoverArtFetcher(
        IEnumerable<ICoverArtProvider> providers,
        ISpotifyAppCredentialsProvider spotifyCredentials,
        IProviderRegistry providerRegistry,
        ILogger<ExternalCoverArtFetcher> logger)
    {
        _providers = providers.ToList();
        _spotifyCredentials = spotifyCredentials;
        _providerRegistry = providerRegistry;
        _logger = logger;
    }

    /// <summary>
    /// Direct constructor used by legacy tests that wire the four upstream clients manually without DI.
    /// </summary>
    public ExternalCoverArtFetcher(
        ICoverArtArchiveClient coverArtArchive,
        ISpotifyCatalogSearchService spotifyCatalog,
        ISpotifyAppCredentialsProvider spotifyCredentials,
        IDeezerCatalogService deezer,
        IAppleMusicCatalogService appleMusic,
        HttpClient imageHttpClient,
        IOptions<MusicEnricherOptions> options,
        ILogger<ExternalCoverArtFetcher> logger,
        IProviderRegistry? providerRegistry = null)
    {
        var downloader = new CoverImageDownloader(imageHttpClient, options, NullLogger<CoverImageDownloader>.Instance);
        _providers =
        [
            new SpotifyCoverArtProvider(spotifyCatalog, spotifyCredentials, downloader),
            new CoverArtArchiveCoverProvider(coverArtArchive, downloader),
            new DeezerCoverArtProvider(deezer, downloader),
            new AppleMusicCoverArtProvider(appleMusic, downloader),
        ];
        _spotifyCredentials = spotifyCredentials;
        _providerRegistry = providerRegistry ?? CreateDefaultRegistry(options);
        _logger = logger;
    }

    public async Task<ExternalCoverArtFetchResult> FetchAsync(ExternalCoverArtQuery query, CancellationToken ct = default)
    {
        var enabled = await _providerRegistry
            .GetEnabledAsync(ProviderCategory.AlbumCover, _providers, p => p.ModuleId, ct)
            .ConfigureAwait(false);
        if (enabled.Count == 0)
            return new ExternalCoverArtFetchResult(null, HadTransientFailure: false, Skipped: true);

        var hadTransientFailure = false;
        foreach (var provider in enabled)
        {
            if (!provider.CanHandle(query))
                continue;

            var (cover, failed) = await TryProviderAsync(provider.Source, () => provider.FetchAsync(query, ct))
                .ConfigureAwait(false);
            hadTransientFailure |= failed;
            if (cover is not null)
                return new ExternalCoverArtFetchResult(cover, hadTransientFailure);
        }

        return new ExternalCoverArtFetchResult(null, hadTransientFailure);
    }

    public async Task<ExternalCoverArtFetchResult> FetchSpotifyAsync(ExternalCoverArtQuery query, CancellationToken ct = default)
    {
        if (!await _providerRegistry.IsEnabledAsync(ProviderModuleIds.CoverSpotify, ct).ConfigureAwait(false))
            return new ExternalCoverArtFetchResult(null, HadTransientFailure: false, Skipped: true);

        var spotifyProvider = _providers.OfType<SpotifyCoverArtProvider>().FirstOrDefault();
        if (spotifyProvider is null)
            return new ExternalCoverArtFetchResult(null, HadTransientFailure: false, Skipped: true);

        var (clientId, clientSecret) = await _spotifyCredentials.ResolveAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            return new ExternalCoverArtFetchResult(null, HadTransientFailure: false, Skipped: true);

        if (!spotifyProvider.CanHandle(query))
            return new ExternalCoverArtFetchResult(null, HadTransientFailure: false);

        var (cover, failed) = await TryProviderAsync(
            spotifyProvider.Source,
            () => spotifyProvider.FetchWithCredentialsAsync(clientId, clientSecret, query, ct))
            .ConfigureAwait(false);
        return new ExternalCoverArtFetchResult(cover, failed);
    }

    internal static string UpgradeItunesArtworkUrl(string url) =>
        AppleMusicCoverArtProvider.UpgradeItunesArtworkUrl(url);

    private async Task<(FetchedCoverArt? Cover, bool Failed)> TryProviderAsync(
        string source, Func<Task<FetchedCoverArt?>> fetch)
    {
        try
        {
            return (await fetch().ConfigureAwait(false), false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ProviderRateLimitedException ex)
        {
            _logger.LogDebug("Cover provider {Source} rate limited; retry after {Delay}s", source, ex.RetryAfter.TotalSeconds);
            return (null, true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cover provider {Source} failed", source);
            return (null, true);
        }
    }

    private static StaticProviderRegistry CreateDefaultRegistry(IOptions<MusicEnricherOptions> options) =>
        new StaticProviderRegistry()
            .Register(ProviderModuleIds.CoverSpotify, ProviderCategory.AlbumCover, 100,
                options.Value.EnableExternalCoverArtFetch && options.Value.EnableSpotifyCovers)
            .Register(ProviderModuleIds.CoverArtArchive, ProviderCategory.AlbumCover, 200,
                options.Value.EnableExternalCoverArtFetch && options.Value.EnableCoverArtArchiveCovers)
            .Register(ProviderModuleIds.CoverDeezer, ProviderCategory.AlbumCover, 300,
                options.Value.EnableExternalCoverArtFetch && options.Value.EnableDeezerCovers)
            .Register(ProviderModuleIds.CoverAppleMusic, ProviderCategory.AlbumCover, 400,
                options.Value.EnableExternalCoverArtFetch && options.Value.EnableAppleMusicCovers);
}
