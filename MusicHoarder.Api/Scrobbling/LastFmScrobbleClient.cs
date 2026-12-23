using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Scrobbling;

public interface ILastFmScrobbleClient
{
    string BuildAuthorizeUrl(string callbackUrl);
    Task<LastFmSessionResult> GetSessionAsync(string token, CancellationToken ct);
    Task<ScrobbleConnectionTestResult> TestConnectionAsync(string sessionKey, CancellationToken ct);
    Task<ScrobbleDeliveryOutcome> UpdateNowPlayingAsync(string sessionKey, ScrobbleTrackPayload track, CancellationToken ct);
    Task<ScrobbleDeliveryOutcome> ScrobbleAsync(string sessionKey, ScrobbleTrackPayload track, DateTime playedAtUtc, CancellationToken ct);
    Task<ScrobbleDeliveryOutcome> ScrobbleBatchAsync(string sessionKey, IReadOnlyList<ScrobbleSubmission> submissions, CancellationToken ct);
}

public sealed class LastFmScrobbleClient(
    HttpClient httpClient,
    IOptionsMonitor<LastFmOptions> options) : ILastFmScrobbleClient
{
    public const string HttpClientName = "LastFmScrobble";
    public const int MaxBatchSize = 50;

    // Last.fm API error codes that are transient (retryable with backoff).
    // 8 = Operation failed, 11 = Service Offline, 16 = Temporarily unavailable, 29 = Rate limit exceeded.
    private static readonly HashSet<int> TransientErrorCodes = [8, 11, 16, 29];

    public string BuildAuthorizeUrl(string callbackUrl)
    {
        var opts = options.CurrentValue;
        if (!opts.IsConfigured)
            throw new InvalidOperationException("Last.fm API key and secret are not configured.");

        var authBase = opts.AuthBaseUrl.TrimEnd('?');
        return $"{authBase}?api_key={Uri.EscapeDataString(opts.ApiKey.Trim())}&cb={Uri.EscapeDataString(callbackUrl)}";
    }

    public async Task<LastFmSessionResult> GetSessionAsync(string token, CancellationToken ct)
    {
        var opts = options.CurrentValue;
        if (!opts.IsConfigured)
            return new LastFmSessionResult(false, null, null, "Last.fm API key and secret are not configured.");

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["method"] = "auth.getSession",
            ["api_key"] = opts.ApiKey.Trim(),
            ["token"] = token.Trim(),
        };

        var query = BuildSignedQueryString(parameters, opts.ApiSecret.Trim());
        var url = $"{opts.ApiBaseUrl}?{query}";

        try
        {
            using var response = await httpClient.GetAsync(url, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (TryParseLastFmError(body, out var errorCode, out var errorMessage))
                return new LastFmSessionResult(false, null, null, $"Last.fm error {errorCode}: {errorMessage}");

            if (!response.IsSuccessStatusCode)
                return new LastFmSessionResult(false, null, null, $"Last.fm returned HTTP {(int)response.StatusCode}.");

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("session", out var session))
                return new LastFmSessionResult(false, null, null, "Last.fm did not return a session.");

            var key = session.TryGetProperty("key", out var k) ? k.GetString() : null;
            var name = session.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (string.IsNullOrWhiteSpace(key))
                return new LastFmSessionResult(false, null, null, "Last.fm returned an empty session key.");

            return new LastFmSessionResult(true, key, name, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new LastFmSessionResult(false, null, null, $"Could not reach Last.fm: {ex.Message}");
        }
    }

    public async Task<ScrobbleConnectionTestResult> TestConnectionAsync(string sessionKey, CancellationToken ct)
    {
        var opts = options.CurrentValue;
        if (!opts.IsConfigured)
            return new ScrobbleConnectionTestResult(false, null, "Last.fm API key and secret are not configured.");

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["method"] = "user.getInfo",
            ["api_key"] = opts.ApiKey.Trim(),
            ["sk"] = sessionKey,
        };

        var query = BuildSignedQueryString(parameters, opts.ApiSecret.Trim());
        var url = $"{opts.ApiBaseUrl}?{query}";

        try
        {
            using var response = await httpClient.GetAsync(url, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (TryParseLastFmError(body, out var errorCode, out var errorMessage))
                return new ScrobbleConnectionTestResult(false, null, $"Last.fm error {errorCode}: {errorMessage}");

            if (!response.IsSuccessStatusCode)
                return new ScrobbleConnectionTestResult(false, null, $"Last.fm returned HTTP {(int)response.StatusCode}.");

            using var doc = JsonDocument.Parse(body);
            string? username = null;
            if (doc.RootElement.TryGetProperty("user", out var userEl)
                && userEl.TryGetProperty("name", out var nameEl))
            {
                username = nameEl.GetString();
            }

            return new ScrobbleConnectionTestResult(true, username, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new ScrobbleConnectionTestResult(false, null, $"Could not reach Last.fm: {ex.Message}");
        }
    }

    public async Task<ScrobbleDeliveryOutcome> UpdateNowPlayingAsync(
        string sessionKey, ScrobbleTrackPayload track, CancellationToken ct)
    {
        var opts = options.CurrentValue;
        if (!opts.IsConfigured)
            return ScrobbleDeliveryOutcome.Permanent("Last.fm API key and secret are not configured.");

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["method"] = "track.updateNowPlaying",
            ["api_key"] = opts.ApiKey.Trim(),
            ["sk"] = sessionKey,
            ["artist"] = track.Artist,
            ["track"] = track.Title,
        };
        AddOptionalTrackParams(parameters, track, index: null);

        return await PostSignedAsync(opts, parameters, ct);
    }

    public Task<ScrobbleDeliveryOutcome> ScrobbleAsync(
        string sessionKey, ScrobbleTrackPayload track, DateTime playedAtUtc, CancellationToken ct) =>
        ScrobbleBatchAsync(sessionKey, [new ScrobbleSubmission(track, playedAtUtc)], ct);

    public async Task<ScrobbleDeliveryOutcome> ScrobbleBatchAsync(
        string sessionKey, IReadOnlyList<ScrobbleSubmission> submissions, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(submissions);
        if (submissions.Count == 0)
            return ScrobbleDeliveryOutcome.Ok();
        if (submissions.Count > MaxBatchSize)
            throw new ArgumentOutOfRangeException(
                nameof(submissions),
                submissions.Count,
                $"Last.fm accepts at most {MaxBatchSize} scrobbles per batch.");

        var opts = options.CurrentValue;
        if (!opts.IsConfigured)
            return ScrobbleDeliveryOutcome.Permanent("Last.fm API key and secret are not configured.");

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["method"] = "track.scrobble",
            ["api_key"] = opts.ApiKey.Trim(),
            ["sk"] = sessionKey,
        };

        for (var i = 0; i < submissions.Count; i++)
        {
            var submission = submissions[i];
            var timestamp = new DateTimeOffset(DateTime.SpecifyKind(submission.PlayedAtUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
            parameters[$"artist[{i}]"] = submission.Track.Artist;
            parameters[$"track[{i}]"] = submission.Track.Title;
            parameters[$"timestamp[{i}]"] = timestamp.ToString(CultureInfo.InvariantCulture);
            AddOptionalTrackParams(parameters, submission.Track, index: i);
        }

        return await PostSignedAsync(opts, parameters, ct);
    }

    private async Task<ScrobbleDeliveryOutcome> PostSignedAsync(
        LastFmOptions opts, Dictionary<string, string> parameters, CancellationToken ct)
    {
        var signature = ComputeSignature(parameters, opts.ApiSecret.Trim());
        var formFields = new List<KeyValuePair<string, string>>(parameters.Count + 2);
        foreach (var kv in parameters)
            formFields.Add(kv);
        formFields.Add(new KeyValuePair<string, string>("api_sig", signature));
        formFields.Add(new KeyValuePair<string, string>("format", "json"));

        try
        {
            using var content = new FormUrlEncodedContent(formFields);
            using var response = await httpClient.PostAsync(opts.ApiBaseUrl, content, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            var retryAfter = ExtractRetryAfter(response);
            if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                return ScrobbleDeliveryOutcome.Transient($"Last.fm HTTP {(int)response.StatusCode}", retryAfter);

            if (TryParseLastFmError(body, out var errorCode, out var errorMessage))
            {
                var msg = $"Last.fm error {errorCode}: {errorMessage}";
                return TransientErrorCodes.Contains(errorCode)
                    ? ScrobbleDeliveryOutcome.Transient(msg, retryAfter)
                    : ScrobbleDeliveryOutcome.Permanent(msg);
            }

            if (!response.IsSuccessStatusCode)
                return ScrobbleDeliveryOutcome.Permanent($"Last.fm HTTP {(int)response.StatusCode}");

            return ScrobbleDeliveryOutcome.Ok();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return ScrobbleDeliveryOutcome.Transient($"Last.fm network error: {ex.Message}");
        }
    }

    private static void AddOptionalTrackParams(
        Dictionary<string, string> parameters, ScrobbleTrackPayload track, int? index)
    {
        var suffix = index.HasValue ? $"[{index.Value}]" : string.Empty;
        if (!string.IsNullOrWhiteSpace(track.Album))
            parameters[$"album{suffix}"] = track.Album;
        if (!string.IsNullOrWhiteSpace(track.AlbumArtist))
            parameters[$"albumArtist{suffix}"] = track.AlbumArtist;
        if (track.TrackNumber is > 0)
            parameters[$"trackNumber{suffix}"] = track.TrackNumber.Value.ToString(CultureInfo.InvariantCulture);
        if (track.DurationSeconds is > 0)
            parameters[$"duration{suffix}"] = track.DurationSeconds.Value.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(track.MusicBrainzRecordingId))
            parameters[$"mbid{suffix}"] = track.MusicBrainzRecordingId;
    }

    /// <summary>
    /// Computes the Last.fm <c>api_sig</c> MD5 signature: sorted key+value pairs (excluding
    /// <c>format</c> and <c>callback</c>) concatenated with <paramref name="apiSecret"/>.
    /// </summary>
    public static string ComputeSignature(IReadOnlyDictionary<string, string> parameters, string apiSecret)
    {
        var sb = new StringBuilder();
        foreach (var kv in parameters
            .Where(kv => !string.Equals(kv.Key, "format", StringComparison.Ordinal)
                && !string.Equals(kv.Key, "callback", StringComparison.Ordinal))
            .OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            sb.Append(kv.Key);
            sb.Append(kv.Value);
        }
        sb.Append(apiSecret);

#pragma warning disable CA5351 // Last.fm Web Services API protocol mandates MD5 for api_sig request signatures.
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
#pragma warning restore CA5351
        return Convert.ToHexStringLower(hash);
    }

    private static string BuildSignedQueryString(IReadOnlyDictionary<string, string> parameters, string apiSecret)
    {
        var sig = ComputeSignature(parameters, apiSecret);
        var parts = parameters
            .Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}")
            .Append($"api_sig={sig}")
            .Append("format=json");
        return string.Join('&', parts);
    }

    private static bool TryParseLastFmError(string body, out int code, out string message)
    {
        code = 0;
        message = string.Empty;
        if (string.IsNullOrWhiteSpace(body))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            if (!doc.RootElement.TryGetProperty("error", out var errorProp) || errorProp.ValueKind != JsonValueKind.Number)
                return false;

            code = errorProp.GetInt32();
            message = doc.RootElement.TryGetProperty("message", out var msgProp)
                ? msgProp.GetString() ?? "Unknown error"
                : "Unknown error";
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static TimeSpan? ExtractRetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is { Delta: { } delta } && delta > TimeSpan.Zero)
            return delta;
        if (response.Headers.RetryAfter is { Date: { } date })
        {
            var remaining = date - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
                return remaining;
        }
        return null;
    }
}
