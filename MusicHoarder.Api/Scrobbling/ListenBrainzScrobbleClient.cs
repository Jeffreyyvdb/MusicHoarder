using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Scrobbling;

public interface IListenBrainzScrobbleClient
{
    Task<ScrobbleConnectionTestResult> ValidateTokenAsync(string baseUrl, string token, CancellationToken ct);
    Task<ScrobbleDeliveryOutcome> UpdateNowPlayingAsync(string baseUrl, string token, ScrobbleTrackPayload track, CancellationToken ct);
    Task<ScrobbleDeliveryOutcome> ScrobbleAsync(string baseUrl, string token, ScrobbleTrackPayload track, DateTime playedAtUtc, CancellationToken ct);
    Task<ScrobbleDeliveryOutcome> ScrobbleBatchAsync(string baseUrl, string token, IReadOnlyList<ScrobbleSubmission> submissions, CancellationToken ct);
}

public sealed class ListenBrainzScrobbleClient(HttpClient httpClient) : IListenBrainzScrobbleClient
{
    public const string HttpClientName = "ListenBrainzScrobble";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Validates and normalizes an optional custom ListenBrainz server URL. Blank/null resolves to
    /// <see cref="UserScrobbleSettings.DefaultListenBrainzBaseUrl"/>.
    /// </summary>
    public static bool TryNormalizeBaseUrl(string? raw, out string normalized, out string? error)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            normalized = UserScrobbleSettings.DefaultListenBrainzBaseUrl;
            error = null;
            return true;
        }

        var trimmed = raw.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            normalized = string.Empty;
            error = "Server URL must be a valid http:// or https:// URL without credentials or query parameters.";
            return false;
        }

        normalized = trimmed.TrimEnd('/');
        error = null;
        return true;
    }

    public static string OriginOf(string baseUrl)
    {
        var uri = new Uri(baseUrl, UriKind.Absolute);
        return $"{uri.Scheme}://{uri.Authority}";
    }

    public async Task<ScrobbleConnectionTestResult> ValidateTokenAsync(
        string baseUrl, string token, CancellationToken ct)
    {
        if (!TryNormalizeBaseUrl(baseUrl, out var normalized, out var urlError))
            return new ScrobbleConnectionTestResult(false, null, urlError);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{normalized}/1/validate-token");
            req.Headers.Authorization = new AuthenticationHeaderValue("Token", token.Trim());

            using var response = await httpClient.SendAsync(req, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                var detail = ExtractErrorMessage(body) ?? $"HTTP {(int)response.StatusCode}";
                return new ScrobbleConnectionTestResult(false, null, $"ListenBrainz rejected the token: {detail}");
            }

            using var doc = JsonDocument.Parse(body);
            var valid = doc.RootElement.TryGetProperty("valid", out var v) && v.ValueKind == JsonValueKind.True;
            var username = doc.RootElement.TryGetProperty("user_name", out var u) ? u.GetString() : null;
            if (!valid)
            {
                var msg = doc.RootElement.TryGetProperty("message", out var m) ? m.GetString() : "Token is invalid.";
                return new ScrobbleConnectionTestResult(false, null, msg ?? "Token is invalid.");
            }

            return new ScrobbleConnectionTestResult(true, username, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new ScrobbleConnectionTestResult(false, null, $"Could not reach ListenBrainz: {ex.Message}");
        }
    }

    public Task<ScrobbleDeliveryOutcome> UpdateNowPlayingAsync(
        string baseUrl, string token, ScrobbleTrackPayload track, CancellationToken ct)
    {
        var payload = new ListenBrainzSubmitRequest(
            "playing_now",
            [new ListenBrainzListenItem(null, BuildTrackMetadata(track))]);
        return SubmitListenAsync(baseUrl, token, payload, ct);
    }

    public Task<ScrobbleDeliveryOutcome> ScrobbleAsync(
        string baseUrl, string token, ScrobbleTrackPayload track, DateTime playedAtUtc, CancellationToken ct) =>
        ScrobbleBatchAsync(baseUrl, token, [new ScrobbleSubmission(track, playedAtUtc)], ct);

    public Task<ScrobbleDeliveryOutcome> ScrobbleBatchAsync(
        string baseUrl, string token, IReadOnlyList<ScrobbleSubmission> submissions, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(submissions);
        if (submissions.Count == 0)
            return Task.FromResult(ScrobbleDeliveryOutcome.Ok());

        var listenType = submissions.Count == 1 ? "single" : "import";
        var items = new List<ListenBrainzListenItem>(submissions.Count);
        foreach (var submission in submissions)
        {
            var unixSeconds = new DateTimeOffset(DateTime.SpecifyKind(submission.PlayedAtUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
            items.Add(new ListenBrainzListenItem(unixSeconds, BuildTrackMetadata(submission.Track)));
        }

        var payload = new ListenBrainzSubmitRequest(listenType, items);
        return SubmitListenAsync(baseUrl, token, payload, ct);
    }

    private async Task<ScrobbleDeliveryOutcome> SubmitListenAsync(
        string baseUrl, string token, ListenBrainzSubmitRequest payload, CancellationToken ct)
    {
        if (!TryNormalizeBaseUrl(baseUrl, out var normalized, out var urlError))
            return ScrobbleDeliveryOutcome.Permanent(urlError ?? "Invalid ListenBrainz server URL.");

        var json = JsonSerializer.Serialize(payload, JsonOptions);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{normalized}/1/submit-listens");
            req.Headers.Authorization = new AuthenticationHeaderValue("Token", token.Trim());
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");

            using var response = await httpClient.SendAsync(req, ct);
            if (response.IsSuccessStatusCode)
                return ScrobbleDeliveryOutcome.Ok();

            var body = await response.Content.ReadAsStringAsync(ct);
            var detail = ExtractErrorMessage(body) ?? $"HTTP {(int)response.StatusCode}";
            var retryAfter = ExtractRetryAfter(response);

            if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                return ScrobbleDeliveryOutcome.Transient($"ListenBrainz {detail}", retryAfter);

            return ScrobbleDeliveryOutcome.Permanent($"ListenBrainz {detail}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return ScrobbleDeliveryOutcome.Transient($"ListenBrainz network error: {ex.Message}");
        }
    }

    private static ListenBrainzTrackMetadata BuildTrackMetadata(ScrobbleTrackPayload track)
    {
        var additional = new ListenBrainzAdditionalInfo(
            DurationMs: track.DurationSeconds is > 0 ? track.DurationSeconds.Value * 1000 : null,
            TrackNumber: track.TrackNumber is > 0 ? track.TrackNumber : null,
            RecordingMbid: string.IsNullOrWhiteSpace(track.MusicBrainzRecordingId) ? null : track.MusicBrainzRecordingId,
            ReleaseMbid: string.IsNullOrWhiteSpace(track.MusicBrainzReleaseId) ? null : track.MusicBrainzReleaseId,
            MediaPlayer: "MusicHoarder",
            SubmissionClient: "MusicHoarder");

        return new ListenBrainzTrackMetadata(
            ArtistName: track.Artist,
            TrackName: track.Title,
            ReleaseName: string.IsNullOrWhiteSpace(track.Album) ? null : track.Album,
            AdditionalInfo: additional);
    }

    private static TimeSpan? ExtractRetryAfter(HttpResponseMessage response)
    {
        var retryAfter = LastFmScrobbleClient.ExtractRetryAfter(response);
        if (retryAfter is not null)
            return retryAfter;

        if (response.Headers.TryGetValues("X-RateLimit-Reset-In", out var values))
        {
            foreach (var v in values)
            {
                if (int.TryParse(v, out var seconds) && seconds > 0)
                    return TimeSpan.FromSeconds(seconds);
            }
        }
        return null;
    }

    private static string? ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
                    return err.GetString();
                if (doc.RootElement.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
                    return msg.GetString();
            }
        }
        catch (JsonException)
        {
            // Fall through to status code.
        }
        return null;
    }

    private sealed record ListenBrainzSubmitRequest(
        [property: JsonPropertyName("listen_type")] string ListenType,
        [property: JsonPropertyName("payload")] IReadOnlyList<ListenBrainzListenItem> Payload);

    private sealed record ListenBrainzListenItem(
        [property: JsonPropertyName("listened_at")] long? ListenedAt,
        [property: JsonPropertyName("track_metadata")] ListenBrainzTrackMetadata TrackMetadata);

    private sealed record ListenBrainzTrackMetadata(
        [property: JsonPropertyName("artist_name")] string ArtistName,
        [property: JsonPropertyName("track_name")] string TrackName,
        [property: JsonPropertyName("release_name")] string? ReleaseName,
        [property: JsonPropertyName("additional_info")] ListenBrainzAdditionalInfo AdditionalInfo);

    private sealed record ListenBrainzAdditionalInfo(
        [property: JsonPropertyName("duration_ms")] int? DurationMs,
        [property: JsonPropertyName("tracknumber")] int? TrackNumber,
        [property: JsonPropertyName("recording_mbid")] string? RecordingMbid,
        [property: JsonPropertyName("release_mbid")] string? ReleaseMbid,
        [property: JsonPropertyName("media_player")] string MediaPlayer,
        [property: JsonPropertyName("submission_client")] string SubmissionClient);
}
