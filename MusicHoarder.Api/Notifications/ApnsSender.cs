using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Notifications;

/// <param name="Environment">The service that took the token: the other one than asked when the
/// token turned out to belong there, so the caller can remember it.</param>
public readonly record struct ApnsResult(PushOutcome Outcome, ApnsEnvironment Environment);

public interface IApnsSender
{
    Task<ApnsResult> SendAsync(
        string token, ApnsEnvironment environment, PushNotification notification, CancellationToken ct);
}

/// <summary>A device token as APNs hands it out: 32 bytes today, written as hex, and allowed to grow.</summary>
public static class ApnsDeviceToken
{
    public const int MinLength = 64;
    public const int MaxLength = 200;

    /// <summary>The token in the one spelling it is stored and sent in, or null when it is not one.</summary>
    public static string? Normalize(string? token)
    {
        var trimmed = token?.Trim();
        if (trimmed is null || trimmed.Length is < MinLength or > MaxLength) return null;
        return trimmed.All(char.IsAsciiHexDigit) ? trimmed.ToLowerInvariant() : null;
    }
}

/// <summary>
/// Delivers one notification to one install of the iPhone app through Apple's push service
/// (APNs, HTTP/2, token-based authentication).
///
/// <para>
/// The two hosts are fixed and the device token is checked to be hex before it becomes part of a
/// path, so nothing a client sent chooses where the server connects. The provider token is an ES256
/// JWT signed with the operator's APNs key; Apple wants it reused, and refuses one older than an
/// hour or one replaced more often than every 20 minutes, hence the cache and its two limits.
/// </para>
/// </summary>
public sealed class ApnsSender(
    IHttpClientFactory httpClients,
    IOptions<ApnsOptions> options,
    TimeProvider time,
    ILogger<ApnsSender> logger) : IApnsSender, IDisposable
{
    public const string HttpClientName = "Apns";

    internal static readonly TimeSpan ProviderTokenLifetime = TimeSpan.FromMinutes(40);
    internal static readonly TimeSpan MinProviderTokenAge = TimeSpan.FromMinutes(20);

    /// <summary>APNs refuses a longer <c>apns-collapse-id</c>.</summary>
    private const int MaxCollapseIdBytes = 64;

    private const int MaxPayloadBytes = 4096;

    /// <summary>More than a lock screen shows; the cap keeps the payload under APNs' 4 KB.</summary>
    private const int MaxTitleLength = 120;

    private const int MaxBodyLength = 400;

    private readonly Lock _tokenLock = new();
    private ECDsa? _key;
    private (string Jwt, DateTimeOffset IssuedAt)? _providerToken;

    private enum Attempt
    {
        Delivered,
        Gone,

        /// <summary>The token is not one of this service's: it may be the other's.</summary>
        WrongService,
        Failed,
    }

    public async Task<ApnsResult> SendAsync(
        string token, ApnsEnvironment environment, PushNotification notification, CancellationToken ct)
    {
        if (!options.Value.IsConfigured) return new(PushOutcome.Failed, environment);
        if (ApnsDeviceToken.Normalize(token) is not { } device) return new(PushOutcome.Gone, environment);

        var first = await PostAsync(device, environment, notification, ct);
        if (first != Attempt.WrongService) return new(Outcome(first), environment);

        // The app guesses its service from how it was built, and guesses wrong for some builds
        // (a development-signed archive, for one). The token itself is valid on exactly one.
        var other = environment == ApnsEnvironment.Production ? ApnsEnvironment.Development : ApnsEnvironment.Production;
        return await PostAsync(device, other, notification, ct) switch
        {
            Attempt.Delivered => new(PushOutcome.Delivered, other),
            Attempt.Failed => new(PushOutcome.Failed, environment),
            _ => new(PushOutcome.Gone, environment),
        };
    }

    private static PushOutcome Outcome(Attempt attempt) => attempt switch
    {
        Attempt.Delivered => PushOutcome.Delivered,
        Attempt.Failed => PushOutcome.Failed,
        _ => PushOutcome.Gone,
    };

    private static string Host(ApnsEnvironment environment) =>
        environment == ApnsEnvironment.Development ? "api.sandbox.push.apple.com" : "api.push.apple.com";

    private async Task<Attempt> PostAsync(
        string device, ApnsEnvironment environment, PushNotification notification, CancellationToken ct)
    {
        var host = Host(environment);
        for (var renewed = false; ; renewed = true)
        {
            var jwt = ProviderToken();
            using var request = BuildRequest(host, device, jwt, notification);
            try
            {
                using var response = await httpClients.CreateClient(HttpClientName).SendAsync(request, ct);
                if (response.IsSuccessStatusCode) return Attempt.Delivered;

                var reason = await ReadReasonAsync(response, ct);
                switch (response.StatusCode, reason)
                {
                    case (HttpStatusCode.Gone, _):
                    case (HttpStatusCode.BadRequest, "Unregistered" or "DeviceTokenNotForTopic"):
                        return Attempt.Gone;
                    case (HttpStatusCode.BadRequest, "BadDeviceToken"):
                        return Attempt.WrongService;
                    case (HttpStatusCode.Forbidden, "ExpiredProviderToken" or "InvalidProviderToken")
                        when !renewed && DropProviderToken(jwt):
                        continue;
                }

                logger.LogWarning("APNs ({Host}) refused a notification: {Status} {Reason}",
                    host, (int)response.StatusCode, reason);
                return Attempt.Failed;
            }
            // The shared resilience pipeline (ServiceDefaults) rejects with its own exceptions once its
            // circuit opens or a timeout fires: a failed delivery like any other, not the end of the fan-out.
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or Polly.ExecutionRejectedException && !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not reach APNs ({Host})", host);
                return Attempt.Failed;
            }
        }
    }

    private HttpRequestMessage BuildRequest(string host, string device, string jwt, PushNotification notification)
    {
        var aps = new JsonObject
        {
            ["alert"] = new JsonObject { ["title"] = Clip(notification.Title, MaxTitleLength), ["body"] = Clip(notification.Body, MaxBodyLength) },
            ["sound"] = "default",
            // Groups a conversation's notifications in Notification Centre.
            ["thread-id"] = CollapseId(notification.Tag),
        };
        if (notification.Badge is { } badge) aps["badge"] = badge;
        var body = new JsonObject
        {
            ["aps"] = aps,
            ["url"] = notification.Url,
            ["userId"] = notification.UserId.ToString(),
            ["type"] = notification.Type,
        };
        // APNs refuses a payload over 4 KB outright. Only a path built from a very long name can
        // get there; without it a tap opens the app where it is, which beats no notification.
        if (Encoding.UTF8.GetByteCount(body.ToJsonString()) > MaxPayloadBytes) body.Remove("url");

        // HttpClient's default version only reaches the requests it builds itself, and APNs
        // speaks nothing but HTTP/2.
        var request = new HttpRequestMessage(HttpMethod.Post, $"https://{host}/3/device/{device}")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("authorization", $"bearer {jwt}");
        request.Headers.TryAddWithoutValidation("apns-topic", options.Value.Topic);
        request.Headers.TryAddWithoutValidation("apns-push-type", "alert");
        request.Headers.TryAddWithoutValidation("apns-priority", notification.Urgent ? "10" : "5");
        request.Headers.TryAddWithoutValidation(
            "apns-expiration", (time.GetUtcNow() + notification.TimeToLive).ToUnixTimeSeconds().ToString());
        request.Headers.TryAddWithoutValidation("apns-collapse-id", CollapseId(notification.Tag));
        return request;
    }

    private static string Clip(string text, int max)
    {
        if (text.Length <= max) return text;
        var cut = max - 1;
        if (char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut].TrimEnd() + "…";
    }

    /// <summary>The tag itself where it fits, else a digest of it: two long tags must not collapse into one.</summary>
    internal static string CollapseId(string tag) =>
        Encoding.UTF8.GetByteCount(tag) <= MaxCollapseIdBytes
            ? tag
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(tag)));

    private string ProviderToken()
    {
        lock (_tokenLock)
        {
            var now = time.GetUtcNow();
            if (_providerToken is { } current && now - current.IssuedAt < ProviderTokenLifetime) return current.Jwt;

            var o = options.Value;
            _key ??= ApnsKey.TryImport(o.PrivateKey)
                ?? throw new InvalidOperationException("Apns:PrivateKey is not an APNs auth key.");
            var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "ES256", kid = o.KeyId.Trim() }));
            var claims = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { iss = o.TeamId.Trim(), iat = now.ToUnixTimeSeconds() }));
            var signingInput = $"{header}.{claims}";
            var signature = _key.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256);
            var jwt = $"{signingInput}.{Base64Url(signature)}";
            _providerToken = (jwt, now);
            return jwt;
        }
    }

    /// <summary>
    /// Forget the provider token APNs refused, so the next request signs a new one. False when
    /// that token is too young to replace: APNs answers a second new token within 20 minutes with
    /// an error of its own, and a young token it refuses is a wrong key, which a new one won't fix.
    /// </summary>
    private bool DropProviderToken(string refused)
    {
        lock (_tokenLock)
        {
            if (_providerToken is not { } current || current.Jwt != refused) return true;
            if (time.GetUtcNow() - current.IssuedAt < MinProviderTokenAge) return false;
            _providerToken = null;
            return true;
        }
    }

    private static string Base64Url(byte[] bytes) => WebEncoders.Base64UrlEncode(bytes);

    /// <summary>APNs explains a refusal as <c>{"reason":"…"}</c>.</summary>
    private static async Task<string> ReadReasonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            if (text.Length is 0 or > 2000) return string.Empty;
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("reason", out var reason)
                && reason.ValueKind == JsonValueKind.String
                    ? reason.GetString() ?? string.Empty
                    : string.Empty;
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or IOException)
        {
            return string.Empty;
        }
    }

    public void Dispose() => _key?.Dispose();
}
