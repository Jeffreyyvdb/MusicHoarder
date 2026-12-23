using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Navidrome;

/// <summary>
/// Immutable snapshot of one configured Navidrome endpoint + account, used so an in-flight sync
/// sweep never mixes song IDs or credentials across a live settings change.
/// </summary>
public sealed record NavidromeConnection(
    string BaseUrl,
    string Username,
    string Password,
    int RequestTimeoutSeconds)
{
    // The endpoint and account only: whether sync is switched on (the options flag or the runtime
    // module) is the caller's check, so toggling it never reads as a different server.
    public static NavidromeConnection? From(NavidromeOptions opts) =>
        opts.HasConnection
            ? new NavidromeConnection(
                opts.BaseUrl.Trim(),
                opts.Username.Trim(),
                opts.Password,
                opts.RequestTimeoutSeconds)
            : null;

    /// <summary>Stable key identifying the server + account (never includes the password).</summary>
    public string TargetKey => $"{NormalizeBaseUrl(BaseUrl)}|{Username}";

    public bool SameTarget(NavidromeConnection? other) =>
        other is not null && string.Equals(TargetKey, other.TargetKey, StringComparison.Ordinal);

    public bool SameEndpointAndCredentials(NavidromeConnection? other) =>
        other is not null
        && SameTarget(other)
        && string.Equals(Password, other.Password, StringComparison.Ordinal);

    public static string NormalizeBaseUrl(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            var origin = uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.Unescaped).ToLowerInvariant();
            var path = uri.AbsolutePath.TrimEnd('/');
            return path.Length == 0 ? origin : origin + path;
        }

        return trimmed;
    }

    /// <summary>Never prints the password.</summary>
    public override string ToString() => TargetKey;
}

/// <summary>
/// Talks to a Navidrome server over its Subsonic API for the like/favorite two-way sync. Auth follows
/// the Subsonic token scheme — a per-request random salt plus <c>md5(password + salt)</c>, so the
/// password never travels in the clear. All calls return 200 even on failure with a
/// <c>{"subsonic-response":{"status":"failed","error":{...}}}</c> envelope, surfaced as
/// <see cref="NavidromeApiException"/>.
/// </summary>
public interface INavidromeClient
{
    /// <summary>Authenticated health check — false on any transport/auth failure (never throws).</summary>
    Task<bool> PingAsync(CancellationToken ct);

    /// <summary>Every currently-starred song (Subsonic <c>getStarred2</c>).</summary>
    Task<IReadOnlyList<NavidromeSong>> GetStarredSongsAsync(CancellationToken ct);

    /// <summary>Song search (Subsonic <c>search3</c>), used to resolve a MusicHoarder song's Navidrome id.</summary>
    Task<IReadOnlyList<NavidromeSong>> SearchSongsAsync(string query, int limit, CancellationToken ct);

    Task StarAsync(string songId, CancellationToken ct);
    Task UnstarAsync(string songId, CancellationToken ct);

    /// <summary>Stars multiple Navidrome song IDs in bounded Subsonic batch requests (repeated <c>id=</c> params).</summary>
    Task StarBatchAsync(IReadOnlyList<string> songIds, CancellationToken ct);

    /// <summary>Unstars multiple Navidrome song IDs in bounded Subsonic batch requests (repeated <c>id=</c> params).</summary>
    Task UnstarBatchAsync(IReadOnlyList<string> songIds, CancellationToken ct);

    /// <summary>
    /// Returns a client bound to one immutable <see cref="NavidromeConnection"/> snapshot so every
    /// call in a sweep talks to the same server and account even if settings change mid-flight.
    /// </summary>
    INavidromeClient ForConnection(NavidromeConnection connection) => this;
}

public sealed class NavidromeSubsonicClient(
    HttpClient httpClient,
    IOptionsMonitor<NavidromeOptions> options,
    ILogger<NavidromeSubsonicClient> logger) : INavidromeClient
{
    // Navidrome implements Subsonic 1.16.1; the version we claim only gates response shape, not features.
    private const string ApiVersion = "1.16.1";

    /// <summary>Max song IDs per <c>star.view</c>/<c>unstar.view</c> GET request.</summary>
    internal const int MaxStarBatchSize = 50;

    /// <summary>Hard ceiling on GET URL length to stay safely under reverse-proxy 4 KB URI limits.</summary>
    internal const int MaxRequestUrlLength = 4000;

    public INavidromeClient ForConnection(NavidromeConnection connection) =>
        new BoundClient(this, connection);

    public Task<bool> PingAsync(CancellationToken ct) =>
        PingAsync(CurrentConnection(), ct);

    public Task<IReadOnlyList<NavidromeSong>> GetStarredSongsAsync(CancellationToken ct) =>
        GetStarredSongsAsync(CurrentConnection(), ct);

    public Task<IReadOnlyList<NavidromeSong>> SearchSongsAsync(string query, int limit, CancellationToken ct) =>
        SearchSongsAsync(CurrentConnection(), query, limit, ct);

    public Task StarAsync(string songId, CancellationToken ct) =>
        StarUnstarBatchAsync(CurrentConnection(), "star", [songId], ct);

    public Task UnstarAsync(string songId, CancellationToken ct) =>
        StarUnstarBatchAsync(CurrentConnection(), "unstar", [songId], ct);

    public Task StarBatchAsync(IReadOnlyList<string> songIds, CancellationToken ct) =>
        StarUnstarBatchAsync(CurrentConnection(), "star", songIds, ct);

    public Task UnstarBatchAsync(IReadOnlyList<string> songIds, CancellationToken ct) =>
        StarUnstarBatchAsync(CurrentConnection(), "unstar", songIds, ct);

    private NavidromeConnection CurrentConnection()
    {
        var opts = options.CurrentValue;
        return new NavidromeConnection(opts.BaseUrl, opts.Username, opts.Password, opts.RequestTimeoutSeconds);
    }

    private async Task<bool> PingAsync(NavidromeConnection connection, CancellationToken ct)
    {
        try
        {
            using var doc = await SendAsync(connection, "ping", query: null, ct);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Navidrome ping failed");
            return false;
        }
    }

    private async Task<IReadOnlyList<NavidromeSong>> GetStarredSongsAsync(NavidromeConnection connection, CancellationToken ct)
    {
        using var doc = await SendAsync(connection, "getStarred2", query: null, ct);
        var root = doc.RootElement.GetProperty("subsonic-response");
        if (!root.TryGetProperty("starred2", out var starred))
            return [];
        return ParseSongs(starred, "song");
    }

    private async Task<IReadOnlyList<NavidromeSong>> SearchSongsAsync(
        NavidromeConnection connection, string query, int limit, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        // Ask only for songs — artistCount/albumCount 0 keeps the payload small.
        var qs = $"query={Uri.EscapeDataString(query)}&songCount={limit}&artistCount=0&albumCount=0";
        using var doc = await SendAsync(connection, "search3", qs, ct);
        var root = doc.RootElement.GetProperty("subsonic-response");
        if (!root.TryGetProperty("searchResult3", out var result))
            return [];
        return ParseSongs(result, "song");
    }

    private async Task StarUnstarBatchAsync(
        NavidromeConnection connection, string method, IReadOnlyList<string> songIds, CancellationToken ct)
    {
        if (songIds.Count == 0)
            return;

        // Auth overhead: "{baseUrl}/rest/{method}.view?u={user}&t={32}&s={24}&v={ApiVersion}&c={ClientName}&f=json"
        var baseOverhead =
            connection.BaseUrl.TrimEnd('/').Length
            + "/rest/".Length + method.Length + ".view?".Length
            + "u=".Length + Uri.EscapeDataString(connection.Username).Length
            + "&t=".Length + 32
            + "&s=".Length + 24
            + "&v=".Length + ApiVersion.Length
            + "&c=".Length + NavidromeOptions.ClientName.Length
            + "&f=json".Length;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var query = new StringBuilder();
        var chunkCount = 0;

        foreach (var rawId in songIds)
        {
            if (string.IsNullOrWhiteSpace(rawId) || !seen.Add(rawId))
                continue;

            var param = $"id={Uri.EscapeDataString(rawId)}";
            // "+1" accounts for the '&' separating auth from query (or separating params within query).
            var projectedLength = baseOverhead + 1 + query.Length + (chunkCount > 0 ? 1 : 0) + param.Length;
            if (chunkCount > 0 && (chunkCount >= MaxStarBatchSize || projectedLength > MaxRequestUrlLength))
            {
                using var _ = await SendAsync(connection, method, query.ToString(), ct);
                query.Clear();
                chunkCount = 0;
            }

            if (chunkCount > 0)
                query.Append('&');
            query.Append(param);
            chunkCount++;
        }

        if (chunkCount > 0)
        {
            using var _ = await SendAsync(connection, method, query.ToString(), ct);
        }
    }

    private async Task<JsonDocument> SendAsync(NavidromeConnection connection, string method, string? query, CancellationToken ct)
    {
        var url = BuildUrl(connection, method, query);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(connection.RequestTimeoutSeconds));

        using var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);

        var root = doc.RootElement.GetProperty("subsonic-response");
        var status = root.TryGetProperty("status", out var s) ? s.GetString() : null;
        if (!string.Equals(status, "ok", StringComparison.Ordinal))
        {
            var code = root.TryGetProperty("error", out var err) && err.TryGetProperty("code", out var c) ? c.GetInt32() : -1;
            var msg = root.TryGetProperty("error", out var err2) && err2.TryGetProperty("message", out var m)
                ? m.GetString() ?? "unknown" : "unknown";
            doc.Dispose();
            throw new NavidromeApiException(code, msg);
        }

        return doc;
    }

    private static string BuildUrl(NavidromeConnection connection, string method, string? query)
    {
        var salt = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
#pragma warning disable CA5351 // Subsonic protocol mandates MD5(password + salt) for token auth.
        var token = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(connection.Password + salt)));
#pragma warning restore CA5351

        var baseUrl = connection.BaseUrl.TrimEnd('/');
        var auth =
            $"u={Uri.EscapeDataString(connection.Username)}&t={token}&s={salt}" +
            $"&v={ApiVersion}&c={NavidromeOptions.ClientName}&f=json";
        var url = $"{baseUrl}/rest/{method}.view?{auth}";
        return string.IsNullOrEmpty(query) ? url : $"{url}&{query}";
    }

    private static IReadOnlyList<NavidromeSong> ParseSongs(JsonElement container, string propertyName)
    {
        if (!container.TryGetProperty(propertyName, out var songs) || songs.ValueKind != JsonValueKind.Array)
            return [];

        var result = new List<NavidromeSong>(songs.GetArrayLength());
        foreach (var el in songs.EnumerateArray())
        {
            var id = GetString(el, "id");
            if (string.IsNullOrEmpty(id))
                continue;

            result.Add(new NavidromeSong(
                Id: id,
                Title: GetString(el, "title"),
                Artist: GetString(el, "artist"),
                Album: GetString(el, "album"),
                Path: GetString(el, "path"),
                MusicBrainzId: NullIfBlank(GetString(el, "musicBrainzId")),
                DurationSeconds: GetInt(el, "duration"),
                Suffix: GetString(el, "suffix")));
        }
        return result;
    }

    private static string? GetString(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? GetInt(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    private static string? NullIfBlank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v;

    private sealed class BoundClient(NavidromeSubsonicClient inner, NavidromeConnection connection) : INavidromeClient
    {
        public Task<bool> PingAsync(CancellationToken ct) => inner.PingAsync(connection, ct);
        public Task<IReadOnlyList<NavidromeSong>> GetStarredSongsAsync(CancellationToken ct) => inner.GetStarredSongsAsync(connection, ct);
        public Task<IReadOnlyList<NavidromeSong>> SearchSongsAsync(string query, int limit, CancellationToken ct) => inner.SearchSongsAsync(connection, query, limit, ct);
        public Task StarAsync(string songId, CancellationToken ct) => inner.StarUnstarBatchAsync(connection, "star", [songId], ct);
        public Task UnstarAsync(string songId, CancellationToken ct) => inner.StarUnstarBatchAsync(connection, "unstar", [songId], ct);
        public Task StarBatchAsync(IReadOnlyList<string> songIds, CancellationToken ct) => inner.StarUnstarBatchAsync(connection, "star", songIds, ct);
        public Task UnstarBatchAsync(IReadOnlyList<string> songIds, CancellationToken ct) => inner.StarUnstarBatchAsync(connection, "unstar", songIds, ct);
        public INavidromeClient ForConnection(NavidromeConnection other) => inner.ForConnection(other);
    }
}
