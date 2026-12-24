using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Download;

/// <summary>
/// Gives a request that arrived without a length (a row of an imported list) its length and ISRC from a
/// catalog before it is fetched: a stored file is only reused, and a search result's length only checked,
/// against a known one. The catalogs are asked without any account's sign-in (Spotify with the app's own
/// credentials, else Deezer).
/// <para>
/// A wrong identity fetches the wrong song, so a name search only counts when the lead artist, the title
/// and its version words all agree. A lookup that fails or finds nothing sure leaves the item as it is.
/// </para>
/// </summary>
public sealed class RequestedTrackIdentity(
    ISpotifyAppCredentialsProvider credentials,
    ISpotifyCatalogSearchService spotify,
    IDeezerCatalogService deezer,
    ILogger<RequestedTrackIdentity> logger)
{
    private const VersionQualifiers AudioVersions =
        VersionQualifier.StrongMask | VersionQualifiers.Edit | VersionQualifiers.Radio | VersionQualifiers.Extended;

    /// <summary>Fills in the items in place; the caller saves them.</summary>
    public async Task FillAsync(IReadOnlyCollection<WishlistItem> items, int concurrency, CancellationToken ct)
    {
        var wanted = items
            .Where(w => w.DurationMs <= 0 && w.SourceUrl is null && w.Origin == WishlistItemOrigin.UserRequested)
            .ToList();
        if (wanted.Count == 0)
            return;

        var (clientId, clientSecret) = wanted.Any(w => w.SpotifyTrackId is not null)
            ? await credentials.ResolveAsync(ct)
            : default;

        await Parallel.ForEachAsync(
            wanted,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, concurrency), CancellationToken = ct },
            async (item, token) =>
            {
                try
                {
                    if (item.SpotifyTrackId is { } trackId
                        && !string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(clientSecret)
                        && await spotify.GetTrackAsync(clientId, clientSecret, trackId, token) is { DurationMs: > 0 } byId)
                    {
                        Apply(item, byId.DurationMs, byId.Isrc);
                        return;
                    }

                    if (await FromDeezerAsync(item, token) is { DurationMs: > 0 } hit)
                        Apply(item, hit.DurationMs, hit.Isrc);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Catalog lookup failed for wishlist item {ItemId} ({Title})",
                        item.Id, LogSanitizer.ForLog(item.Title));
                }
            });
    }

    private static void Apply(WishlistItem item, int durationMs, string? isrc)
    {
        item.DurationMs = durationMs;
        if (string.IsNullOrWhiteSpace(item.Isrc) && ProviderIdentity.NormalizeIsrc(isrc) is { Length: 12 } normalized)
            item.Isrc = normalized;
    }

    private async Task<DeezerCatalogTrack?> FromDeezerAsync(WishlistItem item, CancellationToken ct)
    {
        if (ProviderIdentity.NormalizeIsrc(item.Isrc) is { Length: > 0 } isrc
            && await deezer.LookupByIsrcAsync(isrc, ct) is { } byIsrc
            && IsSameTrack(item, byIsrc))
            return byIsrc;

        var hits = (await deezer.SearchTracksAsync($"{item.Artist} {item.Title}", ct))
            .Where(hit => IsSameTrack(item, hit))
            .ToList();
        var album = TitleNormalizer.NormalizeArtistKey(item.Album);
        var onAlbum = album.Length == 0
            ? []
            : hits.Where(h => TitleNormalizer.NormalizeArtistKey(h.AlbumName) == album).ToList();
        if (onAlbum.Count > 0)
            hits = onAlbum;

        // Hits of clearly different lengths are different cuts, and nothing here says which one was meant.
        if (hits.Count == 0
            || hits.Max(h => h.DurationMs) - hits.Min(h => h.DurationMs) > StoredTrackLookup.DurationTolerance.TotalMilliseconds)
            return null;

        // Only the track's own page carries its ISRC.
        return await deezer.LookupByIdAsync(hits[0].Id, ct) ?? hits[0];
    }

    private static bool IsSameTrack(WishlistItem item, DeezerCatalogTrack hit) =>
        ListImporter.TrackName(item.Artist, item.Title) is { } wanted
        && ListImporter.TrackName(hit.Artist, hit.Title) == wanted
        && (VersionQualifier.Detect(item.Title) & AudioVersions) == (VersionQualifier.Detect(hit.Title) & AudioVersions);
}
