using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.RateLimiting;

namespace MusicHoarder.Api.Spotify;

public class SpotifyApiService(
    IServiceScopeFactory scopeFactory,
    ISpotifyOAuthService oauthService,
    HttpClient httpClient,
    IMemoryCache cache,
    IOwnerLookupService ownerLookup,
    IOptions<MusicEnricherOptions> options,
    ILogger<SpotifyApiService> logger) : ISpotifyApiService
{
    private const string BaseUrl = "https://api.spotify.com/v1";
    private const string PlaylistsCacheKey = "spotify_playlists";
    private static readonly TimeSpan PlaylistsCacheTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RateLimitDefaultDelay = TimeSpan.FromSeconds(5);
    private const int MaxRetries = 3;
    public const int MaxLibraryUris = 40;

    public async Task<SpotifyLikedSongsResponse> GetLikedSongsAsync(int offset = 0, int limit = 50, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 50);
        offset = Math.Max(offset, 0);

        var json = await SendAuthenticatedRequestAsync($"{BaseUrl}/me/tracks?offset={offset}&limit={limit}", ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var total = root.GetProperty("total").GetInt32();
        var entries = root.GetProperty("items");
        var items = ParseSavedTracks(entries);

        return new SpotifyLikedSongsResponse(total, offset, limit, items, entries.GetArrayLength());
    }

    public async Task<SpotifyPlaylistsResponse> GetPlaylistsAsync(CancellationToken ct = default)
    {
        if (cache.TryGetValue(PlaylistsCacheKey, out SpotifyPlaylistsResponse? cached) && cached is not null)
            return cached;

        var allPlaylists = new List<SpotifyPlaylistItem>();
        string? nextUrl = $"{BaseUrl}/me/playlists?limit=50";

        while (nextUrl is not null)
        {
            var json = await SendAuthenticatedRequestAsync(nextUrl, ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            foreach (var item in root.GetProperty("items").EnumerateArray())
            {
                allPlaylists.Add(ParsePlaylist(item));
            }

            nextUrl = root.GetProperty("next").ValueKind == JsonValueKind.String
                ? root.GetProperty("next").GetString()
                : null;
        }

        var response = new SpotifyPlaylistsResponse(allPlaylists);
        cache.Set(PlaylistsCacheKey, response, PlaylistsCacheTtl);
        return response;
    }

    public async Task<SpotifyPlaylistTracksResponse> GetPlaylistTracksAsync(string playlistId, int offset = 0, int limit = 50, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 50);
        offset = Math.Max(offset, 0);

        var fields = "total,items(added_at,track(id,name,duration_ms,external_ids(isrc),artists(name),album(name,images)))";
        var url = $"{BaseUrl}/playlists/{Uri.EscapeDataString(playlistId)}/tracks?offset={offset}&limit={limit}&fields={Uri.EscapeDataString(fields)}";
        var json = await SendAuthenticatedRequestAsync(url, ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var total = root.GetProperty("total").GetInt32();
        var entries = root.GetProperty("items");
        var items = ParsePlaylistTracks(entries);

        return new SpotifyPlaylistTracksResponse(total, offset, limit, items, entries.GetArrayLength());
    }

    public async Task<SpotifyPlaylistLookupResult> GetPlaylistAsync(string playlistId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(playlistId))
            return new SpotifyPlaylistLookupResult(false, null, false, "No playlist id supplied.");

        // Direct playlist fetch works for any accessible playlist id, unlike scanning /me/playlists.
        var fields = "id,name,description,images,owner(display_name),tracks(total)";
        var url = $"{BaseUrl}/playlists/{Uri.EscapeDataString(playlistId)}?fields={Uri.EscapeDataString(fields)}";

        try
        {
            var json = await SendAuthenticatedRequestAsync(url, ct);
            using var doc = JsonDocument.Parse(json);
            return new SpotifyPlaylistLookupResult(true, ParsePlaylist(doc.RootElement), false, null);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // 404: Spotify blocks editorial/algorithmic playlists for personal API apps (since Nov 2024),
            // or the playlist simply doesn't exist. Either way it's unreachable via the Web API.
            return new SpotifyPlaylistLookupResult(false, null, true,
                "Spotify blocks editorial and algorithmic playlists for personal API apps, or the playlist does not exist.");
        }
    }

    public async Task<ISpotifyLibraryWriter> BindLibraryAsync(CancellationToken ct = default)
    {
        var accessToken = await GetAccessTokenAsync(ct);
        var json = await SendAsync($"{BaseUrl}/me", HttpMethod.Get, accessToken, tokenIsBound: true, ct);
        using var doc = JsonDocument.Parse(json);
        var accountId = doc.RootElement.GetProperty("id").GetString()
            ?? throw new InvalidOperationException("Spotify /me returned no account id.");
        return new BoundLibrary(this, accessToken, accountId);
    }

    private sealed class BoundLibrary(SpotifyApiService api, string accessToken, string accountId) : ISpotifyLibraryWriter
    {
        public string AccountId => accountId;

        public async Task<IReadOnlyList<bool>> ContainsAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default)
        {
            var json = await SendAsync($"{BaseUrl}/me/library/contains?uris={LibraryUris(trackIds)}", HttpMethod.Get, ct);
            using var doc = JsonDocument.Parse(json);
            var saved = doc.RootElement.EnumerateArray().Select(e => e.GetBoolean()).ToList();
            if (saved.Count != trackIds.Count)
                throw new InvalidOperationException("Spotify returned a different number of answers than tracks asked about.");
            return saved;
        }

        public Task SaveAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default) =>
            SendAsync($"{BaseUrl}/me/library?uris={LibraryUris(trackIds)}", HttpMethod.Put, ct);

        public Task RemoveAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default) =>
            SendAsync($"{BaseUrl}/me/library?uris={LibraryUris(trackIds)}", HttpMethod.Delete, ct);

        private Task<string> SendAsync(string url, HttpMethod method, CancellationToken ct) =>
            api.SendAsync(url, method, accessToken, tokenIsBound: true, ct);

        private static string LibraryUris(IReadOnlyList<string> trackIds)
        {
            if (trackIds.Count is 0 or > MaxLibraryUris)
                throw new ArgumentOutOfRangeException(nameof(trackIds), $"Spotify takes 1 to {MaxLibraryUris} tracks per call.");
            return string.Join(',', trackIds.Select(id => Uri.EscapeDataString($"spotify:track:{id}")));
        }
    }

    private async Task<string> SendAuthenticatedRequestAsync(string url, CancellationToken ct) =>
        await SendAsync(url, HttpMethod.Get, await GetAccessTokenAsync(ct), tokenIsBound: false, ct);

    /// <param name="tokenIsBound">
    /// The caller is tied to <paramref name="accessToken"/>'s account (<see cref="BindLibraryAsync"/>), so a
    /// 401 is not answered by refreshing and reloading whatever token is stored by then, and a rate limit
    /// is reported with Spotify's Retry-After for the caller to wait out.
    /// </param>
    private async Task<string> SendAsync(string url, HttpMethod method, string accessToken, bool tokenIsBound, CancellationToken ct)
    {
        for (var attempt = 0; attempt <= MaxRetries; attempt++)
        {
            var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            var response = await httpClient.SendAsync(request, ct);

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                // A wait past the cap (an exhausted quota asks for hours) is not slept out: the 429
                // surfaces instead of hanging the sync, as an HttpRequestException below or, for a bound
                // token, with the wait Spotify asked for.
                var asked = RetryAfterHeader.Read(response, DateTimeOffset.UtcNow);
                var retryAfter = asked ?? RateLimitDefaultDelay;
                if (retryAfter <= TimeSpan.FromSeconds(options.Value.SpotifyApiMaxInlineRetryAfterSeconds)
                    && attempt < MaxRetries)
                {
                    logger.LogWarning("Spotify rate limited. Retrying after {Delay}s (attempt {Attempt}/{Max})",
                        retryAfter.TotalSeconds, attempt + 1, MaxRetries);
                    await Task.Delay(retryAfter, ct);
                    continue;
                }

                if (tokenIsBound)
                    throw new SpotifyRateLimitException("Spotify rate limited the request.", asked);
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                if (attempt == 0 && !tokenIsBound)
                {
                    logger.LogInformation("Spotify returned 401, attempting token refresh");
                    var refreshResult = await oauthService.RefreshAccessTokenAsync(ct);
                    if (refreshResult.Success)
                    {
                        accessToken = await GetAccessTokenAsync(ct);
                        continue;
                    }
                }

                throw new SpotifyNotConnectedException();
            }

            // Transient upstream errors (502/503/504 — Spotify gateway hiccups, and 500s) abort a
            // paged operation on a single blip otherwise. Retry with exponential backoff so a long
            // liked-songs/playlist snapshot survives one bad response instead of failing the whole run.
            if ((int)response.StatusCode >= 500 && attempt < MaxRetries)
            {
                var backoff = TimeSpan.FromSeconds(Math.Pow(2, attempt)); // 1s, 2s, 4s
                logger.LogWarning("Spotify returned {Status}. Retrying after {Delay}s (attempt {Attempt}/{Max})",
                    (int)response.StatusCode, backoff.TotalSeconds, attempt + 1, MaxRetries);
                await Task.Delay(backoff, ct);
                continue;
            }

            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(ct);
        }

        throw new SpotifyRateLimitException("Spotify API rate limit exceeded after maximum retries.");
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        await oauthService.EnsureValidTokenAsync(ct);

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var ownerId = ownerLookup.OwnerUserId;
        var settings = await db.SpotifySettings
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.OwnerUserId == ownerId, ct);

        if (settings is null || !settings.IsConnected || string.IsNullOrWhiteSpace(settings.AccessToken))
            throw new SpotifyNotConnectedException();

        return settings.AccessToken;
    }

    private static List<SpotifyTrackItem> ParseSavedTracks(JsonElement items)
    {
        var result = new List<SpotifyTrackItem>();
        foreach (var item in items.EnumerateArray())
        {
            var addedAt = item.GetProperty("added_at").GetDateTime();
            var track = item.GetProperty("track");
            var parsed = ParseTrackObject(track, addedAt);
            if (parsed is not null)
                result.Add(parsed);
        }
        return result;
    }

    private static List<SpotifyTrackItem> ParsePlaylistTracks(JsonElement items)
    {
        var result = new List<SpotifyTrackItem>();
        foreach (var item in items.EnumerateArray())
        {
            var addedAt = item.TryGetProperty("added_at", out var addedAtProp) && addedAtProp.ValueKind == JsonValueKind.String
                ? addedAtProp.GetDateTime()
                : DateTime.MinValue;

            if (!item.TryGetProperty("track", out var track) || track.ValueKind == JsonValueKind.Null)
                continue;

            var parsed = ParseTrackObject(track, addedAt);
            if (parsed is not null)
                result.Add(parsed);
        }
        return result;
    }

    private static SpotifyTrackItem? ParseTrackObject(JsonElement track, DateTime addedAt)
    {
        if (track.ValueKind == JsonValueKind.Null)
            return null;

        var id = track.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
            ? idProp.GetString() ?? ""
            : "";

        if (string.IsNullOrEmpty(id))
            return null;

        var name = track.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
            ? nameProp.GetString() ?? ""
            : "";

        var durationMs = track.TryGetProperty("duration_ms", out var durProp)
            ? durProp.GetInt32()
            : 0;

        var artist = "";
        if (track.TryGetProperty("artists", out var artists) && artists.ValueKind == JsonValueKind.Array)
        {
            var artistNames = new List<string>();
            foreach (var a in artists.EnumerateArray())
            {
                if (a.TryGetProperty("name", out var an) && an.ValueKind == JsonValueKind.String)
                    artistNames.Add(an.GetString()!);
            }
            artist = string.Join(", ", artistNames);
        }

        var album = "";
        string? albumArt = null;
        if (track.TryGetProperty("album", out var albumObj) && albumObj.ValueKind == JsonValueKind.Object)
        {
            if (albumObj.TryGetProperty("name", out var albumName) && albumName.ValueKind == JsonValueKind.String)
                album = albumName.GetString() ?? "";

            if (albumObj.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array && images.GetArrayLength() > 0)
            {
                var firstImage = images[0];
                if (firstImage.TryGetProperty("url", out var imgUrl) && imgUrl.ValueKind == JsonValueKind.String)
                    albumArt = imgUrl.GetString();
            }
        }

        string? isrc = null;
        if (track.TryGetProperty("external_ids", out var externalIds) && externalIds.ValueKind == JsonValueKind.Object
            && externalIds.TryGetProperty("isrc", out var isrcProp) && isrcProp.ValueKind == JsonValueKind.String)
            isrc = isrcProp.GetString();

        return new SpotifyTrackItem(id, name, artist, album, albumArt, durationMs, addedAt, isrc);
    }

    private static SpotifyPlaylistItem ParsePlaylist(JsonElement item)
    {
        var id = item.GetProperty("id").GetString() ?? "";
        var name = item.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
            ? nameProp.GetString() ?? ""
            : "";

        string? description = null;
        if (item.TryGetProperty("description", out var descProp) && descProp.ValueKind == JsonValueKind.String)
            description = descProp.GetString();

        string? imageUrl = null;
        if (item.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array && images.GetArrayLength() > 0)
        {
            if (images[0].TryGetProperty("url", out var imgUrl) && imgUrl.ValueKind == JsonValueKind.String)
                imageUrl = imgUrl.GetString();
        }

        var trackCount = 0;
        if (item.TryGetProperty("tracks", out var tracks) && tracks.TryGetProperty("total", out var totalProp))
            trackCount = totalProp.GetInt32();

        string? ownerName = null;
        if (item.TryGetProperty("owner", out var owner) && owner.TryGetProperty("display_name", out var ownerNameProp))
            ownerName = ownerNameProp.GetString();

        return new SpotifyPlaylistItem(id, name, description, imageUrl, trackCount, ownerName);
    }
}

public class SpotifyNotConnectedException() : Exception("Spotify is not connected.");

public class SpotifyRateLimitException(string message, TimeSpan? retryAfter = null) : Exception(message)
{
    /// <summary>How long Spotify asked to be left alone, when it said.</summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
