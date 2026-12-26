using MusicHoarder.Api.Enrichment;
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

            var (cover, failed) = await TryProviderAsync(provider.Source, () => provider.FetchAsync(query, ct), ct)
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
            () => spotifyProvider.FetchWithCredentialsAsync(clientId, clientSecret, query, ct),
            ct)
            .ConfigureAwait(false);
        return new ExternalCoverArtFetchResult(cover, failed);
    }

    private async Task<(FetchedCoverArt? Cover, bool Failed)> TryProviderAsync(
        string source, Func<Task<FetchedCoverArt?>> fetch, CancellationToken ct)
    {
        try
        {
            return (await fetch().ConfigureAwait(false), false);
        }
        // Without a cancel it is the provider's own timeout, and the next provider still gets its turn.
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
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
}
