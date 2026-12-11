using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using MusicHoarder.Api.Notifications;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Notifications;

internal static class TestPush
{
    /// <summary>A device token of the shape APNs hands out: 32 bytes as hex.</summary>
    public static string Token(char fill = 'a') => new(fill, 64);

    /// <summary>A valid base64url-encoded 65-byte uncompressed P-256 public key (starts with 0x04).</summary>
    public static string ValidP256dh()
    {
        var point = new byte[65];
        point[0] = 0x04;
        point[1] = 0x01;
        return WebEncoders.Base64UrlEncode(point);
    }

    /// <summary>A valid base64url-encoded 16-byte Web Push authentication secret.</summary>
    public static string ValidAuth() => WebEncoders.Base64UrlEncode(new byte[16]);

    /// <summary>A fresh APNs auth key, as the PEM a .p8 file holds.</summary>
    public static string NewKeyPem()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return key.ExportPkcs8PrivateKeyPem();
    }

    public static ApnsOptions Apns(bool configured = true) => configured
        ? new ApnsOptions { TeamId = "TEAM123456", KeyId = "KEY1234567", PrivateKey = "set" }
        : new ApnsOptions();

    public static PushDispatcher Dispatcher(
        MusicHoarderDbContext db,
        IWebPushSender? web = null,
        IApnsSender? apns = null,
        bool apnsConfigured = true,
        bool enabled = true) =>
        new(
            db,
            web ?? new RecordingWebSender(),
            apns ?? new RecordingApnsSender(),
            Microsoft.Extensions.Options.Options.Create(new WebPushOptions { Enabled = enabled }),
            Microsoft.Extensions.Options.Options.Create(Apns(apnsConfigured)),
            TimeProvider.System);

    public static WebPushSubscription Subscription(Guid userId, string endpoint) => new()
    {
        UserId = userId,
        Endpoint = endpoint,
        P256dh = "key",
        Auth = "auth",
        CreatedAtUtc = DateTime.UtcNow,
    };

    public static ApnsDevice Device(Guid userId, string token, ApnsEnvironment environment = ApnsEnvironment.Production) => new()
    {
        UserId = userId,
        Token = token,
        Environment = environment,
        CreatedAtUtc = DateTime.UtcNow,
    };
}

internal sealed class RecordingWebSender : IWebPushSender
{
    public List<(string Endpoint, WebPushMessage Message)> Sent { get; } = [];
    public HashSet<string> Gone { get; } = [];
    public HashSet<string> Failing { get; } = [];

    public Task<PushOutcome> SendAsync(string endpoint, string p256dh, string auth, WebPushMessage message, CancellationToken ct)
    {
        Sent.Add((endpoint, message));
        return Task.FromResult(
            Gone.Contains(endpoint) ? PushOutcome.Gone
            : Failing.Contains(endpoint) ? PushOutcome.Failed
            : PushOutcome.Delivered);
    }
}

internal sealed class RecordingApnsSender : IApnsSender
{
    public List<(string Token, ApnsEnvironment Environment, PushNotification Notification)> Sent { get; } = [];

    /// <summary>What APNs answers for a token; one not named here is delivered where it was sent.</summary>
    public Dictionary<string, ApnsResult> Answers { get; } = [];

    public Task<ApnsResult> SendAsync(string token, ApnsEnvironment environment, PushNotification notification, CancellationToken ct)
    {
        Sent.Add((token, environment, notification));
        return Task.FromResult(Answers.TryGetValue(token, out var answer) ? answer : new ApnsResult(PushOutcome.Delivered, environment));
    }
}
