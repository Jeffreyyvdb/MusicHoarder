using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MusicHoarder.Api.Download.Cookies;

public enum YouTubeSignInState { SignedIn, SignedOut, Unknown }

public sealed record YouTubeCookieCheck(
    YouTubeSignInState State,
    DateTimeOffset CheckedAtUtc,
    string? AccountName,
    string? ChannelHandle,
    string? Email,
    string? Error);

public sealed record YouTubeConfig(bool? LoggedIn, string? ApiKey, string? ClientVersion);

public sealed record YouTubeAccount(string? Name, string? ChannelHandle, string? Email);

public interface IYouTubeCookieChecker
{
    /// <summary>Asks YouTube whether these cookies are signed in. Answers from a 15-minute cache unless <paramref name="force"/>.</summary>
    Task<YouTubeCookieCheck> CheckAsync(IReadOnlyList<YtCookie> cookies, bool force, CancellationToken ct);
}

/// <summary>
/// Loads youtube.com with the cookies and reads whether the page considers the visitor logged in, then
/// asks the account menu who it is. Everything it learns from YouTube's pages is parsed by pure static
/// functions; a network or format failure is <see cref="YouTubeSignInState.Unknown"/>, never a verdict.
/// </summary>
public sealed partial class YouTubeCookieChecker(
    IHttpClientFactory httpClientFactory,
    TimeProvider clock,
    ILogger<YouTubeCookieChecker> logger) : IYouTubeCookieChecker
{
    public const string HttpClientName = "youtube-cookie-check";

    private const string Origin = "https://www.youtube.com";
    private const string UserAgent =
        "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36";
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    private readonly ConcurrentDictionary<string, YouTubeCookieCheck> _cache = new();

    public async Task<YouTubeCookieCheck> CheckAsync(IReadOnlyList<YtCookie> cookies, bool force, CancellationToken ct)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(NetscapeCookies.Serialize(cookies))));
        if (!force && _cache.TryGetValue(key, out var cached) && clock.GetUtcNow() - cached.CheckedAtUtc < CacheFor)
            return cached;

        var result = await RunAsync(cookies, ct).ConfigureAwait(false);
        if (_cache.Count > 8)
            _cache.Clear();
        _cache[key] = result;
        return result;
    }

    private async Task<YouTubeCookieCheck> RunAsync(IReadOnlyList<YtCookie> cookies, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var header = NetscapeCookies.CookieHeader(cookies, now);
        if (header is null)
            return Unknown(now, "no unexpired youtube.com cookies");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            var http = httpClientFactory.CreateClient(HttpClientName);

            using var page = new HttpRequestMessage(HttpMethod.Get, Origin + "/");
            Decorate(page, header);
            using var pageResponse = await http.SendAsync(page, timeout.Token).ConfigureAwait(false);
            if (!pageResponse.IsSuccessStatusCode)
                return Unknown(now, $"YouTube answered HTTP {(int)pageResponse.StatusCode}");

            var config = ParseConfig(await pageResponse.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
            if (config.LoggedIn is null)
                return Unknown(now, "YouTube's page did not say whether the cookies are signed in");
            if (config.LoggedIn == false)
                return new YouTubeCookieCheck(YouTubeSignInState.SignedOut, now, null, null, null, null);

            var account = await TryReadAccountAsync(http, cookies, header, config, now, timeout.Token).ConfigureAwait(false);
            return new YouTubeCookieCheck(YouTubeSignInState.SignedIn, now, account?.Name, account?.ChannelHandle, account?.Email, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogInformation("YouTube cookie check failed: {ErrorType}", ex.GetType().Name);
            return Unknown(now, ex is OperationCanceledException ? "timed out" : ex.GetType().Name);
        }
    }

    private async Task<YouTubeAccount?> TryReadAccountAsync(
        HttpClient http, IReadOnlyList<YtCookie> cookies, string cookieHeader, YouTubeConfig config, DateTimeOffset now, CancellationToken ct)
    {
        var sapisid = cookies.FirstOrDefault(c => NetscapeCookies.IsYouTube(c.Domain) && c.Name == "SAPISID")?.Value
            ?? cookies.FirstOrDefault(c => NetscapeCookies.IsYouTube(c.Domain) && c.Name == "__Secure-3PAPISID")?.Value;
        if (sapisid is null || config.ClientVersion is null)
            return null;

        try
        {
            var url = $"{Origin}/youtubei/v1/account/account_menu?prettyPrint=false"
                + (config.ApiKey is null ? "" : $"&key={Uri.EscapeDataString(config.ApiKey)}");
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            Decorate(request, cookieHeader);
            request.Headers.TryAddWithoutValidation("Authorization", $"SAPISIDHASH {SapisidHash(sapisid, now.ToUnixTimeSeconds())}");
            request.Headers.TryAddWithoutValidation("Origin", Origin);
            request.Headers.TryAddWithoutValidation("X-Origin", Origin);
            request.Headers.TryAddWithoutValidation("X-Goog-AuthUser", "0");
            request.Content = new StringContent(
                JsonSerializer.Serialize(new { context = new { client = new { clientName = "WEB", clientVersion = config.ClientVersion } } }),
                Encoding.UTF8, "application/json");

            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
            return ParseAccount(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Being signed in is already established; the name is a courtesy.
            logger.LogInformation("YouTube account lookup failed: {ErrorType}", ex.GetType().Name);
            return null;
        }
    }

    private static void Decorate(HttpRequestMessage request, string cookieHeader)
    {
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue("en-US"));
        request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
    }

    private static YouTubeCookieCheck Unknown(DateTimeOffset now, string error) =>
        new(YouTubeSignInState.Unknown, now, null, null, null, error);

    public static string SapisidHash(string sapisid, long unixSeconds)
    {
#pragma warning disable CA5350 // YouTube SAPISIDHASH authorization header requires SHA-1 by protocol.
        var digest = SHA1.HashData(Encoding.UTF8.GetBytes($"{unixSeconds} {sapisid} {Origin}"));
#pragma warning restore CA5350
        return $"{unixSeconds}_{Convert.ToHexStringLower(digest)}";
    }

    public static YouTubeConfig ParseConfig(string html)
    {
        bool? loggedIn = LoggedInPattern().Match(html) is { Success: true } m ? m.Groups[1].Value == "true" : null;
        return new YouTubeConfig(
            loggedIn,
            ApiKeyPattern().Match(html) is { Success: true } k ? k.Groups[1].Value : null,
            ClientVersionPattern().Match(html) is { Success: true } v ? v.Groups[1].Value : null);
    }

    /// <summary>
    /// Finds <c>activeAccountHeaderRenderer</c> anywhere in an account-menu response; where it sits
    /// varies between YouTube's layouts. Null when it is absent or carries no name at all.
    /// </summary>
    public static YouTubeAccount? ParseAccount(string json)
    {
        JsonElement? renderer;
        try
        {
            using var doc = JsonDocument.Parse(json);
            renderer = Find(doc.RootElement, "activeAccountHeaderRenderer")?.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
        if (renderer is not { } r)
            return null;

        var account = new YouTubeAccount(Text(r, "accountName"), Text(r, "channelHandle"), Text(r, "email"));
        return account.Name is null && account.ChannelHandle is null && account.Email is null ? null : account;
    }

    private static JsonElement? Find(JsonElement e, string name)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                {
                    if (p.Name == name)
                        return p.Value;
                    if (Find(p.Value, name) is { } inner)
                        return inner;
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in e.EnumerateArray())
                    if (Find(item, name) is { } inner)
                        return inner;
                break;
        }
        return null;
    }

    private static string? Text(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out var node) || node.ValueKind != JsonValueKind.Object)
            return null;
        if (node.TryGetProperty("simpleText", out var simple) && simple.ValueKind == JsonValueKind.String)
            return Clean(simple.GetString());
        if (node.TryGetProperty("runs", out var runs) && runs.ValueKind == JsonValueKind.Array)
        {
            var joined = string.Concat(runs.EnumerateArray()
                .Select(r => r.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null));
            return Clean(joined);
        }
        return null;
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    [GeneratedRegex("\"LOGGED_IN\"\\s*:\\s*(true|false)")]
    private static partial Regex LoggedInPattern();

    [GeneratedRegex("\"INNERTUBE_API_KEY\"\\s*:\\s*\"([^\"]+)\"")]
    private static partial Regex ApiKeyPattern();

    [GeneratedRegex("\"INNERTUBE_CLIENT_VERSION\"\\s*:\\s*\"([^\"]+)\"")]
    private static partial Regex ClientVersionPattern();
}
