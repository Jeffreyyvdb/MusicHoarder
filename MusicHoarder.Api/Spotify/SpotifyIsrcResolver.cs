using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Spotify;

/// <summary>
/// Best-effort resolution of a Spotify track id from an ISRC using the app (client-credentials) catalog
/// search. Used when snapshotting a Deezer discover playlist so a track that also exists on Spotify shares
/// the owner's cross-provider dedupe key. Returns null (never throws) when credentials are missing, the
/// ISRC is empty, or nothing matches — the caller inserts the item with a null Spotify id.
/// </summary>
public interface ISpotifyIsrcSession
{
    Task<string?> ResolveTrackIdByIsrcAsync(string? isrc, CancellationToken ct = default);

    Task<SpotifyIsrcLookup> LookupTrackIdByIsrcAsync(string? isrc, CancellationToken ct = default);
}

public interface ISpotifyIsrcResolver
{
    Task<string?> ResolveTrackIdByIsrcAsync(string? isrc, CancellationToken ct = default);

    /// <summary>
    /// The same lookup for a caller that remembers a miss: it says whether Spotify answered at all, so a
    /// lookup that failed is not remembered as "no such track". Never throws either.
    /// </summary>
    Task<SpotifyIsrcLookup> LookupTrackIdByIsrcAsync(string? isrc, CancellationToken ct = default);

    /// <summary>
    /// Resolves Spotify app credentials once and returns a reusable, thread-safe session for batch ISRC
    /// lookups without opening a new DI scope or querying <see cref="SpotifySettings"/> per track.
    /// </summary>
    Task<ISpotifyIsrcSession> CreateSessionAsync(CancellationToken ct = default) =>
        Task.FromResult<ISpotifyIsrcSession>(new DelegatingSpotifyIsrcSession(this));
}

internal sealed class DelegatingSpotifyIsrcSession(ISpotifyIsrcResolver resolver) : ISpotifyIsrcSession
{
    public Task<string?> ResolveTrackIdByIsrcAsync(string? isrc, CancellationToken ct = default) =>
        resolver.ResolveTrackIdByIsrcAsync(isrc, ct);

    public Task<SpotifyIsrcLookup> LookupTrackIdByIsrcAsync(string? isrc, CancellationToken ct = default) =>
        resolver.LookupTrackIdByIsrcAsync(isrc, ct);
}

public sealed class SpotifyIsrcResolver(
    ISpotifyCatalogSearchService catalog,
    IServiceScopeFactory scopeFactory,
    IOwnerLookupService ownerLookup,
    IOptions<SpotifyOptions> options,
    ILogger<SpotifyIsrcResolver> logger) : ISpotifyIsrcResolver
{
    public async Task<string?> ResolveTrackIdByIsrcAsync(string? isrc, CancellationToken ct = default) =>
        (await LookupTrackIdByIsrcAsync(isrc, ct)).TrackId;

    public async Task<SpotifyIsrcLookup> LookupTrackIdByIsrcAsync(string? isrc, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(isrc))
            return SpotifyIsrcLookup.NotFound;

        var session = await CreateSessionAsync(ct);
        return await session.LookupTrackIdByIsrcAsync(isrc, ct);
    }

    public async Task<ISpotifyIsrcSession> CreateSessionAsync(CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        // Runs from background sweeps / Task.Run continuations where the HTTP user is gone, so scope the
        // settings read to the owner explicitly and bypass the ambient tenant filter.
        var ownerId = ownerLookup.OwnerUserId;
        var settings = await db.SpotifySettings
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.OwnerUserId == ownerId, ct);

        var (clientId, clientSecret) = SpotifyAppCredentialsResolver.Resolve(settings, options.Value);
        return new SpotifyIsrcSession(catalog, clientId, clientSecret, logger);
    }

    private sealed class SpotifyIsrcSession(
        ISpotifyCatalogSearchService catalog,
        string? clientId,
        string? clientSecret,
        ILogger<SpotifyIsrcResolver> logger) : ISpotifyIsrcSession
    {
        public async Task<string?> ResolveTrackIdByIsrcAsync(string? isrc, CancellationToken ct = default) =>
            (await LookupTrackIdByIsrcAsync(isrc, ct)).TrackId;

        public async Task<SpotifyIsrcLookup> LookupTrackIdByIsrcAsync(string? isrc, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(isrc))
                return SpotifyIsrcLookup.NotFound;

            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
                return SpotifyIsrcLookup.Unanswered;

            try
            {
                return await catalog.LookupTrackIdByIsrcAsync(clientId, clientSecret, isrc, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug("Spotify ISRC resolution failed for {Isrc}: {Message}", isrc, ex.Message);
                return SpotifyIsrcLookup.Unanswered;
            }
        }
    }
}
