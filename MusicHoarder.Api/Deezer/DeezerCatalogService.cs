using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.RateLimiting;

namespace MusicHoarder.Api.Deezer;

/// <summary>
/// Free, no-auth Deezer catalog access (<c>api.deezer.com</c>). Mirrors the Spotify catalog
/// service shape (in-memory cache + shared token-bucket rate limiter), minus the OAuth dance.
/// This class owns the transport — URLs, rate limiting, 429 and quota-body retries, caching and
/// playlist paging. Reading the catalog lookups' bodies into records is
/// <see cref="DeezerCatalogJson"/>'s job; the Discover browse readers are still local to this class.
/// </summary>
public sealed class DeezerCatalogService(
    HttpClient httpClient,
    IMemoryCache cache,
    IOptions<MusicEnricherOptions> options,
    ILogger<DeezerCatalogService> logger) : IDeezerCatalogService
{
    private const string BaseUrl = "https://api.deezer.com";
    private static readonly TimeSpan RateLimitDefaultDelay = TimeSpan.FromSeconds(5);
    private const int MaxRetries = 3;

    private static readonly ReconfigurableRateLimiter RateLimiter = new();

    public async Task<DeezerCatalogTrack?> LookupByIsrcAsync(string isrc, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(isrc))
            return null;

        var cacheKey = $"deezer_isrc:{isrc}";
        if (cache.TryGetValue(cacheKey, out DeezerCatalogTrack? cached))
            return cached;

        var json = await GetAsync($"{BaseUrl}/track/isrc:{Uri.EscapeDataString(isrc)}", ct);
        if (json is null)
            return null; // a failed request is not remembered as "not found"
        var track = DeezerCatalogJson.ParseTrackDetail(json);
        CacheTrack(cacheKey, track);
        return track;
    }

    public Task<IReadOnlyList<DeezerCatalogTrack>> SearchTracksAsync(string query, CancellationToken ct = default) =>
        SearchTracksAsync(query, options.Value.DeezerApiSearchLimit, ct);

    public async Task<IReadOnlyList<DeezerCatalogTrack>> SearchTracksAsync(string query, int limit, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var opts = options.Value;
        limit = Math.Clamp(limit, 1, 50);
        var cacheKey = BuildSearchCacheKey(query, limit);
        if (cache.TryGetValue(cacheKey, out IReadOnlyList<DeezerCatalogTrack>? cached) && cached is not null)
            return cached;

        var url = $"{BaseUrl}/search?q={Uri.EscapeDataString(query)}&limit={limit}";
        var json = await GetAsync(url, ct);
        // A failed request reads as no hits here, but is not remembered as one.
        if (json is null)
            return [];
        var tracks = DeezerCatalogJson.ParseSearchResponse(json);
        cache.Set(cacheKey, tracks, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(Math.Max(1, opts.DeezerApiSearchCacheMinutes)),
        });
        return tracks;
    }

    public async Task<string?> GetPreviewUrlAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        var json = await GetAsync($"{BaseUrl}/track/{Uri.EscapeDataString(id)}", ct);
        return json is null ? null : DeezerCatalogJson.ParseTrackDetail(json)?.PreviewUrl;
    }

    /// <summary>Hydrate a search hit to full detail (ISRC / release year / track position).</summary>
    public async Task<DeezerCatalogTrack?> LookupByIdAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        var cacheKey = $"deezer_track:{id}";
        if (cache.TryGetValue(cacheKey, out DeezerCatalogTrack? cached))
            return cached;

        var json = await GetAsync($"{BaseUrl}/track/{Uri.EscapeDataString(id)}", ct);
        if (json is null)
            return null; // a failed request is not remembered as "not found"
        var track = DeezerCatalogJson.ParseTrackDetail(json);
        CacheTrack(cacheKey, track);
        return track;
    }

    public async Task<string?> SearchAlbumIdAsync(string artist, string album, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(album)) return null;
        var query = $"{artist} {album}".Trim();
        var json = await GetAsync($"{BaseUrl}/search/album?q={Uri.EscapeDataString(query)}&limit=5", ct);
        return json is null ? null : DeezerCatalogJson.ParseFirstAlbumId(json);
    }

    public Task<IReadOnlyList<DeezerAlbumCandidate>> SearchAlbumCandidatesAsync(string artist, string album, CancellationToken ct = default) =>
        string.IsNullOrWhiteSpace(album) ? Task.FromResult<IReadOnlyList<DeezerAlbumCandidate>>([]) : SearchAlbumsAsync($"{artist} {album}".Trim(), 5, ct);

    public async Task<IReadOnlyList<DeezerAlbumCandidate>> SearchAlbumsAsync(string query, int limit, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];

        limit = Math.Clamp(limit, 1, 50);
        var cacheKey = $"deezer_album_search:{HashKey($"{limit}|{query}")}";
        if (cache.TryGetValue(cacheKey, out IReadOnlyList<DeezerAlbumCandidate>? cached) && cached is not null)
            return cached;

        var json = await GetAsync($"{BaseUrl}/search/album?q={Uri.EscapeDataString(query)}&limit={limit}", ct);
        if (json is null) return [];
        var candidates = DeezerCatalogJson.ParseAlbumCandidates(json);
        CacheFor(cacheKey, candidates, options.Value.DeezerApiSearchCacheMinutes);
        return candidates;
    }

    public Task<IReadOnlyList<DeezerArtistCandidate>> SearchArtistCandidatesAsync(string name, CancellationToken ct = default) =>
        SearchArtistsAsync(name, 5, throwOnFailure: true, ct);

    public Task<IReadOnlyList<DeezerArtistCandidate>> SearchArtistsAsync(string query, int limit, CancellationToken ct = default) =>
        SearchArtistsAsync(query, limit, throwOnFailure: false, ct);

    private async Task<IReadOnlyList<DeezerArtistCandidate>> SearchArtistsAsync(string query, int limit, bool throwOnFailure, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];

        limit = Math.Clamp(limit, 1, 50);
        var cacheKey = $"deezer_artist_search:{HashKey($"{limit}|{query}")}";
        if (cache.TryGetValue(cacheKey, out IReadOnlyList<DeezerArtistCandidate>? cached) && cached is not null)
            return cached;

        var json = await GetAsync($"{BaseUrl}/search/artist?q={Uri.EscapeDataString(query)}&limit={limit}", ct, throwOnFailure);
        if (json is null) return [];
        var candidates = DeezerCatalogJson.ParseArtistCandidates(json);
        CacheFor(cacheKey, candidates, options.Value.DeezerApiSearchCacheMinutes);
        return candidates;
    }

    public async Task<IReadOnlyList<DeezerCatalogTrack>?> GetArtistTopTracksAsync(string artistId, int limit, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(artistId)) return null;

        limit = Math.Clamp(limit, 1, 50);
        var cacheKey = $"deezer_artist_top:{artistId}:{limit}";
        if (cache.TryGetValue(cacheKey, out IReadOnlyList<DeezerCatalogTrack>? cached) && cached is not null)
            return cached;

        var json = await GetAsync($"{BaseUrl}/artist/{Uri.EscapeDataString(artistId)}/top?limit={limit}", ct);
        if (json is null) return null;
        var tracks = DeezerCatalogJson.ParseSearchResponse(json);
        CacheFor(cacheKey, tracks, Math.Clamp(options.Value.DeezerBrowseCacheMinutes, 1, 60));
        return tracks;
    }

    public async Task<DeezerAlbumDetail?> GetAlbumAsync(string albumId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(albumId)) return null;

        var cacheKey = $"deezer_album:{albumId}";
        if (cache.TryGetValue(cacheKey, out DeezerAlbumDetail? cached) && cached is not null)
            return cached;

        var json = await GetAsync($"{BaseUrl}/album/{Uri.EscapeDataString(albumId)}", ct, throwOnFailure: true);
        var album = json is null ? null : DeezerCatalogJson.ParseAlbum(json);
        if (album is null) return null;

        // The embedded list stops at 25 tracks and carries no disc or position, so the tracklist is
        // always read from /tracks. A tracklist that cannot be read whole fails the album: a caller
        // that saves one (Get album, the canonical album fetch) must never take a part for the whole.
        var tracks = await GetAlbumTracksAsync(albumId, ct);
        if (tracks.Count == 0) return null;
        album = album with { Tracks = tracks };

        CacheFor(cacheKey, album, Math.Clamp(options.Value.DeezerBrowseCacheMinutes, 1, 60));
        return album;
    }

    public async Task<string?> GetAlbumCoverUrlAsync(string albumId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(albumId)) return null;
        if (cache.TryGetValue($"deezer_album:{albumId}", out DeezerAlbumDetail? cached) && cached is not null)
            return cached.CoverUrl;

        var json = await GetAsync($"{BaseUrl}/album/{Uri.EscapeDataString(albumId)}", ct);
        return json is null ? null : DeezerCatalogJson.ParseAlbum(json)?.CoverUrl;
    }

    /// <summary>Every track of an album, in pages. Throws when a page cannot be read.</summary>
    private async Task<IReadOnlyList<DeezerAlbumTrackItem>> GetAlbumTracksAsync(string albumId, CancellationToken ct)
    {
        const int pageSize = 100;
        var all = new List<DeezerAlbumTrackItem>();
        for (var index = 0; index < 10_000; index += pageSize)
        {
            var json = await GetAsync($"{BaseUrl}/album/{Uri.EscapeDataString(albumId)}/tracks?index={index}&limit={pageSize}", ct, throwOnFailure: true);
            var page = (json is null ? null : DeezerCatalogJson.ParseAlbumTracksPage(json))
                ?? throw new HttpRequestException($"Deezer returned an unreadable tracklist page for album {albumId}.");
            all.AddRange(page.Tracks);
            if (!page.HasNext) return all;
            // A page that promises more but holds nothing would end the list early, unnoticed.
            if (page.Tracks.Count == 0)
                throw new HttpRequestException($"Deezer returned an empty tracklist page with more to come for album {albumId}.");
        }

        throw new HttpRequestException($"Album {albumId} lists more tracks than MusicHoarder reads.");
    }

    public async Task<DeezerArtistCandidate?> GetArtistAsync(string artistId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(artistId)) return null;
        var json = await GetAsync($"{BaseUrl}/artist/{Uri.EscapeDataString(artistId)}", ct, throwOnFailure: true);
        return json is null ? null : DeezerCatalogJson.ParseArtistDetail(json);
    }

    public async Task<IReadOnlyList<DeezerArtistRelease>?> GetArtistReleasesAsync(string artistId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(artistId)) return null;

        // Cached briefly: the artist page and a follow's baseline ask for the same listing back to back.
        var cacheKey = $"deezer_artist_releases:{artistId}";
        if (cache.TryGetValue(cacheKey, out IReadOnlyList<DeezerArtistRelease>? cached) && cached is not null)
            return cached;

        const int pageSize = 100;
        var all = new List<DeezerArtistRelease>();
        for (var index = 0; index <= 2_000; index += pageSize)
        {
            var json = await GetAsync($"{BaseUrl}/artist/{Uri.EscapeDataString(artistId)}/albums?index={index}&limit={pageSize}", ct);
            if (json is null) return null;
            var page = DeezerCatalogJson.ParseArtistReleasesPage(json);
            if (page is null) return null;
            all.AddRange(page.Value.Releases);
            if (!page.Value.HasNext || page.Value.Releases.Count == 0) break;
        }

        cache.Set(cacheKey, (IReadOnlyList<DeezerArtistRelease>)all, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(Math.Clamp(options.Value.DeezerBrowseCacheMinutes, 1, 60)),
        });
        return all;
    }

    // --- Playlists (subscriptions and pasted links) ---

    public async Task<DeezerPlaylistSummary?> GetPlaylistAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;

        var cacheKey = $"deezer_playlist:{id}";
        if (cache.TryGetValue(cacheKey, out DeezerPlaylistSummary? cached))
            return cached;

        var json = await GetAsync($"{BaseUrl}/playlist/{Uri.EscapeDataString(id)}", ct);
        if (json is null) return null;
        var playlist = ParsePlaylistSummary(json);
        cache.Set(cacheKey, playlist, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(Math.Max(1, options.Value.DeezerBrowseCacheMinutes)),
        });
        return playlist;
    }

    public async Task<DeezerPlaylistTracksResult> GetPlaylistTracksAsync(string id, int? maxTracks = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return new DeezerPlaylistTracksResult([], IsComplete: true);

        const int pageSize = 100;
        var all = new List<DeezerPlaylistTrack>();
        var index = 0;
        while (true)
        {
            var json = await GetAsync($"{BaseUrl}/playlist/{Uri.EscapeDataString(id)}/tracks?index={index}&limit={pageSize}", ct);
            if (json is null)
                // A page fetch failed mid-run (non-429 error). Return what we have flagged incomplete so
                // callers don't persist a checksum that would permanently hide the never-fetched tail.
                return new DeezerPlaylistTracksResult(all, IsComplete: false);

            if (ParsePlaylistTracksPage(json) is not var (page, hasNext))
                return new DeezerPlaylistTracksResult(all, IsComplete: false);
            all.AddRange(page);

            // Honor a caller-supplied cap (the detail browse view only previews a bounded slice) so a
            // huge editorial playlist can't page thousands of tracks in the request path. A capped fetch
            // is not "complete".
            if (maxTracks is { } cap && all.Count >= cap)
            {
                if (all.Count > cap) all.RemoveRange(cap, all.Count - cap);
                return new DeezerPlaylistTracksResult(all, IsComplete: false);
            }

            // Follow paging via the presence of a `next` link; fall back to page-size heuristics so a
            // provider that omits `next` still terminates. Guard against runaway loops.
            if (!hasNext || page.Count == 0 || page.Count < pageSize) break;
            index += pageSize;
            if (index > 10_000) break;
        }

        return new DeezerPlaylistTracksResult(all, IsComplete: true);
    }

    private static DeezerPlaylistSummary? ParsePlaylistSummary(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return ParsePlaylistElement(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static DeezerPlaylistSummary? ParsePlaylistElement(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;

        var id = el.TryGetProperty("id", out var idEl)
            ? idEl.ValueKind switch
            {
                JsonValueKind.Number => idEl.GetInt64().ToString(),
                JsonValueKind.String => idEl.GetString() ?? "",
                _ => "",
            }
            : "";
        if (string.IsNullOrEmpty(id)) return null;

        var title = el.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? "" : "";
        string? description = el.TryGetProperty("description", out var dEl) && dEl.ValueKind == JsonValueKind.String
            ? dEl.GetString().NullIfBlank()
            : null;
        var cover = FirstString(el, "picture_xl", "picture_big", "picture_medium", "picture");
        var trackCount = el.TryGetProperty("nb_tracks", out var nbEl) && nbEl.ValueKind == JsonValueKind.Number ? nbEl.GetInt32() : 0;
        string? checksum = el.TryGetProperty("checksum", out var cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString() : null;

        string? creator = null;
        if (el.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object &&
            user.TryGetProperty("name", out var un) && un.ValueKind == JsonValueKind.String)
            creator = un.GetString();
        else if (el.TryGetProperty("creator", out var cr) && cr.ValueKind == JsonValueKind.Object &&
            cr.TryGetProperty("name", out var crn) && crn.ValueKind == JsonValueKind.String)
            creator = crn.GetString();

        return new DeezerPlaylistSummary(id, title, description, cover, trackCount, creator, checksum);
    }

    /// <summary>Null when the body is an error or unreadable, which is not an empty page.</summary>
    private static (IReadOnlyList<DeezerPlaylistTrack> Tracks, bool HasNext)? ParsePlaylistTracksPage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return null;

            var list = new List<DeezerPlaylistTrack>();
            foreach (var t in data.EnumerateArray())
            {
                if (t.ValueKind != JsonValueKind.Object) continue;
                var id = t.TryGetProperty("id", out var idEl)
                    ? idEl.ValueKind switch
                    {
                        JsonValueKind.Number => idEl.GetInt64().ToString(),
                        JsonValueKind.String => idEl.GetString() ?? "",
                        _ => "",
                    }
                    : "";
                if (string.IsNullOrEmpty(id)) continue;

                var title = t.TryGetProperty("title", out var tiEl) && tiEl.ValueKind == JsonValueKind.String ? tiEl.GetString() ?? "" : "";
                var durSec = t.TryGetProperty("duration", out var duEl) && duEl.ValueKind == JsonValueKind.Number ? duEl.GetInt32() : 0;

                var artist = "";
                if (t.TryGetProperty("artist", out var aEl) && aEl.ValueKind == JsonValueKind.Object &&
                    aEl.TryGetProperty("name", out var an) && an.ValueKind == JsonValueKind.String)
                    artist = an.GetString() ?? "";

                string? album = null;
                string? cover = null;
                if (t.TryGetProperty("album", out var albEl) && albEl.ValueKind == JsonValueKind.Object)
                {
                    if (albEl.TryGetProperty("title", out var alt) && alt.ValueKind == JsonValueKind.String)
                        album = alt.GetString().NullIfBlank();
                    cover = FirstString(albEl, "cover_medium", "cover_big", "cover_xl", "cover");
                }

                list.Add(new DeezerPlaylistTrack(id, title, artist, album, durSec * 1000, cover));
            }

            var hasNext = root.TryGetProperty("next", out var nextEl) && nextEl.ValueKind == JsonValueKind.String
                && !string.IsNullOrEmpty(nextEl.GetString());
            return (list, hasNext);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? FirstString(JsonElement el, params string[] names)
    {
        foreach (var name in names)
        {
            if (el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
            {
                var s = v.GetString();
                if (!string.IsNullOrEmpty(s)) return s;
            }
        }
        return null;
    }

    private void CacheTrack(string cacheKey, DeezerCatalogTrack? track) =>
        cache.Set(cacheKey, track, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(Math.Max(1, options.Value.DeezerApiSearchCacheMinutes)),
        });

    /// <summary>GET with rate limiting + retry; returns the raw JSON body or null on failure.
    /// Throws <see cref="ProviderRateLimitedException"/> when Deezer signals quota exhaustion.
    /// With <paramref name="throwOnFailure"/>, an HTTP error throws <see cref="HttpRequestException"/>
    /// instead: Deezer answers a missing id with 200 and an error body, so an HTTP error is an outage,
    /// and a caller that reports "not found" must be able to tell the two apart.</summary>
    private async Task<string?> GetAsync(string url, CancellationToken ct, bool throwOnFailure = false)
    {
        using var lease = await RateLimiter.AcquireAsync(options.Value.DeezerApiRequestsPerSecond, ct);
        if (!lease.IsAcquired)
        {
            logger.LogWarning("Deezer rate limiter could not grant a permit (disposed or canceled)");
            return null;
        }

        for (var attempt = 0; attempt <= MaxRetries; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", "MusicHoarder/1.0 (https://github.com/Jeffreyyvdb/MusicHoarder)");

            var response = await httpClient.SendAsync(request, ct);

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retryAfter = RetryAfterHeader.Read(response, DateTimeOffset.UtcNow) ?? RateLimitDefaultDelay;
                logger.LogWarning("Deezer rate limited (HTTP 429). Retry after {Delay}s (attempt {Attempt}/{Max})",
                    retryAfter.TotalSeconds, attempt + 1, MaxRetries);
                if (attempt < MaxRetries && retryAfter <= RetryAfterHeader.MaxInlineWait)
                {
                    await Task.Delay(retryAfter, ct);
                    continue;
                }

                throw new ProviderRateLimitedException(retryAfter);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errBody = await response.Content.ReadAsStringAsync(ct);
                logger.LogWarning("Deezer request failed: {Status} {Body}", (int)response.StatusCode, errBody);
                if (throwOnFailure)
                    throw new HttpRequestException($"Deezer answered HTTP {(int)response.StatusCode}.", null, response.StatusCode);
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(ct);
            if (DeezerCatalogJson.IsQuotaError(json))
            {
                logger.LogWarning("Deezer quota exceeded (error body). Retry after {Delay}s (attempt {Attempt}/{Max})",
                    RateLimitDefaultDelay.TotalSeconds, attempt + 1, MaxRetries);
                if (attempt < MaxRetries)
                {
                    await Task.Delay(RateLimitDefaultDelay, ct);
                    continue;
                }

                throw new ProviderRateLimitedException(RateLimitDefaultDelay);
            }

            return json;
        }

        return null;
    }

    private static string BuildSearchCacheKey(string query, int limit) => $"deezer_search:{HashKey($"{limit}|{query}")}";

    private static string HashKey(string raw) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));

    private void CacheFor<T>(string cacheKey, T value, int minutes) =>
        cache.Set(cacheKey, value, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(Math.Max(1, minutes)),
        });
}
