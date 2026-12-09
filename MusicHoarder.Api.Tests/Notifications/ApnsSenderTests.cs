using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Notifications;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Notifications;

/// <summary>What the server says to Apple's push service, and what it makes of each answer.</summary>
public class ApnsSenderTests
{
    private const string TeamId = "TEAM123456";
    private const string KeyId = "KEY1234567";
    private static readonly string Device = TestPush.Token('a');
    private static readonly DateTimeOffset Start = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static PushNotification Chat(int? badge = 3, bool urgent = true, string tag = "chat-abc") =>
        new("chat", TestUsers.FriendId, "Owner", "Listen to this", "/chats/abc", tag, TimeSpan.FromDays(2), urgent) { Badge = badge };

    [Fact]
    public async Task A_notification_is_posted_to_the_devices_own_service_as_apns_wants_it()
    {
        var apns = new Apns();

        var result = await apns.Sender.SendAsync(Device, ApnsEnvironment.Production, Chat(), CancellationToken.None);

        Assert.Equal(new ApnsResult(PushOutcome.Delivered, ApnsEnvironment.Production), result);
        var request = Assert.Single(apns.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"https://api.push.apple.com/3/device/{Device}", request.Uri);
        Assert.Equal(HttpVersion.Version20, request.Version);
        Assert.Equal(HttpVersionPolicy.RequestVersionExact, request.VersionPolicy);
        Assert.Equal("com.musichoarder.app", request.Headers["apns-topic"]);
        Assert.Equal("alert", request.Headers["apns-push-type"]);
        Assert.Equal("10", request.Headers["apns-priority"]);
        Assert.Equal((Start + TimeSpan.FromDays(2)).ToUnixTimeSeconds().ToString(), request.Headers["apns-expiration"]);
        Assert.Equal("chat-abc", request.Headers["apns-collapse-id"]);
        Assert.Equal(
            $$"""{"aps":{"alert":{"title":"Owner","body":"Listen to this"},"sound":"default","thread-id":"chat-abc","badge":3},"url":"/chats/abc","userId":"{{TestUsers.FriendId}}","type":"chat"}""",
            request.Body);
    }

    [Fact]
    public async Task A_development_token_goes_to_the_sandbox_and_a_quiet_notification_at_low_priority()
    {
        var apns = new Apns();

        await apns.Sender.SendAsync(Device, ApnsEnvironment.Development, Chat(badge: null, urgent: false), CancellationToken.None);

        var request = Assert.Single(apns.Requests);
        Assert.Equal($"https://api.sandbox.push.apple.com/3/device/{Device}", request.Uri);
        Assert.Equal("5", request.Headers["apns-priority"]);
        Assert.False(JsonDocument.Parse(request.Body).RootElement.GetProperty("aps").TryGetProperty("badge", out _));
    }

    [Fact]
    public async Task The_provider_token_is_an_es256_jwt_the_keys_public_half_verifies()
    {
        var apns = new Apns();

        await apns.Sender.SendAsync(Device, ApnsEnvironment.Production, Chat(), CancellationToken.None);

        var authorization = Assert.Single(apns.Requests).Headers["authorization"];
        Assert.StartsWith("bearer ", authorization);
        var parts = authorization["bearer ".Length..].Split('.');
        Assert.Equal(3, parts.Length);
        Assert.Equal($$"""{"alg":"ES256","kid":"{{KeyId}}"}""", Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(parts[0])));
        Assert.Equal(
            $$"""{"iss":"{{TeamId}}","iat":{{Start.ToUnixTimeSeconds()}}}""",
            Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(parts[1])));
        Assert.True(apns.Key.VerifyData(
            Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), WebEncoders.Base64UrlDecode(parts[2]), HashAlgorithmName.SHA256));
    }

    [Fact]
    public async Task One_provider_token_serves_until_it_nears_apples_hour_then_a_new_one_is_signed()
    {
        var apns = new Apns();

        await apns.Sender.SendAsync(Device, ApnsEnvironment.Production, Chat(), CancellationToken.None);
        apns.Time.Advance(TimeSpan.FromMinutes(39));
        await apns.Sender.SendAsync(Device, ApnsEnvironment.Production, Chat(), CancellationToken.None);
        apns.Time.Advance(TimeSpan.FromMinutes(2));
        await apns.Sender.SendAsync(Device, ApnsEnvironment.Production, Chat(), CancellationToken.None);

        var tokens = apns.Requests.Select(r => r.Headers["authorization"]).ToList();
        Assert.Equal(tokens[0], tokens[1]);
        Assert.NotEqual(tokens[0], tokens[2]);
    }

    [Theory]
    [InlineData(HttpStatusCode.Gone, "Unregistered")]
    [InlineData(HttpStatusCode.BadRequest, "Unregistered")]
    [InlineData(HttpStatusCode.BadRequest, "DeviceTokenNotForTopic")]
    public async Task A_token_apns_no_longer_knows_for_this_app_is_gone(HttpStatusCode status, string reason)
    {
        var apns = new Apns().Answer(status, reason);

        var result = await apns.Sender.SendAsync(Device, ApnsEnvironment.Production, Chat(), CancellationToken.None);

        Assert.Equal(PushOutcome.Gone, result.Outcome);
        Assert.Single(apns.Requests);
    }

    [Fact]
    public async Task A_token_refused_as_bad_is_tried_on_the_other_service_and_kept_there_when_it_works()
    {
        var apns = new Apns().Answer(HttpStatusCode.BadRequest, "BadDeviceToken").Answer(HttpStatusCode.OK);

        var result = await apns.Sender.SendAsync(Device, ApnsEnvironment.Production, Chat(), CancellationToken.None);

        Assert.Equal(new ApnsResult(PushOutcome.Delivered, ApnsEnvironment.Development), result);
        Assert.Equal(
            [$"https://api.push.apple.com/3/device/{Device}", $"https://api.sandbox.push.apple.com/3/device/{Device}"],
            apns.Requests.Select(r => r.Uri));
    }

    [Fact]
    public async Task A_token_both_services_refuse_is_gone()
    {
        var apns = new Apns()
            .Answer(HttpStatusCode.BadRequest, "BadDeviceToken")
            .Answer(HttpStatusCode.BadRequest, "BadDeviceToken");

        var result = await apns.Sender.SendAsync(Device, ApnsEnvironment.Development, Chat(), CancellationToken.None);

        Assert.Equal(new ApnsResult(PushOutcome.Gone, ApnsEnvironment.Development), result);
        Assert.Equal("https://api.push.apple.com/3/device/" + Device, apns.Requests[1].Uri);
    }

    [Fact]
    public async Task A_token_is_not_given_up_on_because_the_other_service_was_down()
    {
        var apns = new Apns()
            .Answer(HttpStatusCode.BadRequest, "BadDeviceToken")
            .Answer(HttpStatusCode.ServiceUnavailable, "ServiceUnavailable");

        var result = await apns.Sender.SendAsync(Device, ApnsEnvironment.Production, Chat(), CancellationToken.None);

        Assert.Equal(new ApnsResult(PushOutcome.Failed, ApnsEnvironment.Production), result);
    }

    [Theory]
    [InlineData("ExpiredProviderToken")]
    [InlineData("InvalidProviderToken")]
    public async Task A_provider_token_apns_stopped_taking_is_replaced_and_the_notification_sent_again(string reason)
    {
        var apns = new Apns();
        await apns.Sender.SendAsync(Device, ApnsEnvironment.Production, Chat(), CancellationToken.None);
        apns.Time.Advance(TimeSpan.FromMinutes(25));
        apns.Answer(HttpStatusCode.Forbidden, reason).Answer(HttpStatusCode.OK);

        var result = await apns.Sender.SendAsync(Device, ApnsEnvironment.Production, Chat(), CancellationToken.None);

        Assert.Equal(PushOutcome.Delivered, result.Outcome);
        Assert.Equal(3, apns.Requests.Count);
        Assert.Equal(apns.Requests[0].Headers["authorization"], apns.Requests[1].Headers["authorization"]);
        Assert.NotEqual(apns.Requests[1].Headers["authorization"], apns.Requests[2].Headers["authorization"]);
    }

    [Fact]
    public async Task A_fresh_provider_token_apns_refuses_is_a_failure_not_a_reason_to_sign_another()
    {
        var apns = new Apns().Answer(HttpStatusCode.Forbidden, "InvalidProviderToken");

        var result = await apns.Sender.SendAsync(Device, ApnsEnvironment.Production, Chat(), CancellationToken.None);
        await apns.Sender.SendAsync(Device, ApnsEnvironment.Production, Chat(), CancellationToken.None);

        Assert.Equal(PushOutcome.Failed, result.Outcome);
        Assert.Equal(2, apns.Requests.Count);
        Assert.Equal(apns.Requests[0].Headers["authorization"], apns.Requests[1].Headers["authorization"]);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "TooManyRequests")]
    [InlineData(HttpStatusCode.InternalServerError, "InternalServerError")]
    [InlineData(HttpStatusCode.BadRequest, "PayloadEmpty")]
    [InlineData(HttpStatusCode.Forbidden, "BadCertificateEnvironment")]
    public async Task Any_other_refusal_is_a_failure_that_keeps_the_device(HttpStatusCode status, string reason)
    {
        var apns = new Apns().Answer(status, reason);

        var result = await apns.Sender.SendAsync(Device, ApnsEnvironment.Production, Chat(), CancellationToken.None);

        Assert.Equal(new ApnsResult(PushOutcome.Failed, ApnsEnvironment.Production), result);
        Assert.Single(apns.Requests);
    }

    [Fact]
    public async Task An_unreachable_apns_is_a_failure()
    {
        var apns = new Apns { Unreachable = true };

        var result = await apns.Sender.SendAsync(Device, ApnsEnvironment.Production, Chat(), CancellationToken.None);

        Assert.Equal(PushOutcome.Failed, result.Outcome);
    }

    [Theory]
    [InlineData("not-a-token")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/../x")]
    public async Task Something_that_is_not_a_device_token_never_becomes_a_request(string token)
    {
        var apns = new Apns();

        var result = await apns.Sender.SendAsync(token, ApnsEnvironment.Production, Chat(), CancellationToken.None);

        Assert.Equal(PushOutcome.Gone, result.Outcome);
        Assert.Empty(apns.Requests);
    }

    [Fact]
    public async Task A_tag_too_long_for_a_collapse_id_is_sent_as_a_digest_that_still_tells_tags_apart()
    {
        var apns = new Apns();
        var longTag = "release-" + new string('x', 80);

        await apns.Sender.SendAsync(Device, ApnsEnvironment.Production, Chat(tag: longTag + "-one"), CancellationToken.None);
        await apns.Sender.SendAsync(Device, ApnsEnvironment.Production, Chat(tag: longTag + "-two"), CancellationToken.None);

        var ids = apns.Requests.Select(r => r.Headers["apns-collapse-id"]).ToList();
        Assert.All(ids, id => Assert.True(Encoding.UTF8.GetByteCount(id) <= 64));
        Assert.NotEqual(ids[0], ids[1]);
    }

    [Fact]
    public async Task An_open_circuit_in_the_resilience_pipeline_is_a_failed_delivery_not_an_exception()
    {
        var apns = new Apns { Throws = new Polly.CircuitBreaker.BrokenCircuitException() };

        var result = await apns.Sender.SendAsync(Device, ApnsEnvironment.Production, Chat(), CancellationToken.None);

        Assert.Equal(PushOutcome.Failed, result.Outcome);
    }

    [Fact]
    public async Task A_notification_built_from_a_very_long_name_stays_within_apns_4_kb()
    {
        var apns = new Apns();
        var name = new string('音', 512);
        var release = new PushNotification(
            "release", TestUsers.FriendId, $"New from {name}", $"{name} (album)",
            $"/library?artist={Uri.EscapeDataString(name)}", $"release-{name}", TimeSpan.FromDays(3), Urgent: false);

        await apns.Sender.SendAsync(Device, ApnsEnvironment.Production, release, CancellationToken.None);

        var request = Assert.Single(apns.Requests);
        Assert.True(Encoding.UTF8.GetByteCount(request.Body) <= 4096, $"payload is {Encoding.UTF8.GetByteCount(request.Body)} bytes");
        var aps = JsonDocument.Parse(request.Body).RootElement.GetProperty("aps");
        Assert.StartsWith("New from 音", aps.GetProperty("alert").GetProperty("title").GetString());
        Assert.True(Encoding.UTF8.GetByteCount(aps.GetProperty("thread-id").GetString()!) <= 64);
    }

    private sealed record Sent(
        HttpMethod Method, string Uri, System.Version Version, HttpVersionPolicy VersionPolicy,
        Dictionary<string, string> Headers, string Body);

    /// <summary>Apple's side, scripted: every request is recorded, and answered 200 unless told otherwise.</summary>
    private sealed class Apns : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Queue<(HttpStatusCode Status, string? Reason)> _answers = new();

        public Apns()
        {
            Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            Sender = new ApnsSender(
                this,
                Microsoft.Extensions.Options.Options.Create(new ApnsOptions
                {
                    TeamId = TeamId,
                    KeyId = KeyId,
                    PrivateKey = Key.ExportPkcs8PrivateKeyPem(),
                }),
                Time,
                NullLogger<ApnsSender>.Instance);
        }

        public ECDsa Key { get; }
        public ManualTime Time { get; } = new(Start);
        public ApnsSender Sender { get; }
        public List<Sent> Requests { get; } = [];
        public bool Unreachable { get; init; }
        public Exception? Throws { get; init; }

        public Apns Answer(HttpStatusCode status, string? reason = null)
        {
            _answers.Enqueue((status, reason));
            return this;
        }

        public HttpClient CreateClient(string name)
        {
            Assert.Equal(ApnsSender.HttpClientName, name);
            return new HttpClient(this, disposeHandler: false);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(new Sent(
                request.Method,
                request.RequestUri!.AbsoluteUri,
                request.Version,
                request.VersionPolicy,
                request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase),
                await request.Content!.ReadAsStringAsync(ct)));
            if (Unreachable) throw new HttpRequestException("no route to host");
            if (Throws is not null) throw Throws;

            var (status, reason) = _answers.Count > 0 ? _answers.Dequeue() : (HttpStatusCode.OK, null);
            var response = new HttpResponseMessage(status);
            if (reason is not null) response.Content = new StringContent($$"""{"reason":"{{reason}}"}""");
            return response;
        }
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}

public class ApnsKeyTests
{
    public static TheoryData<string> Spellings()
    {
        var pem = TestPush.NewKeyPem();
        var body = string.Concat(pem.Split('\n').Where(line => !line.StartsWith("-----", StringComparison.Ordinal)).Select(line => line.Trim()));
        return new TheoryData<string>
        {
            pem,
            pem.ReplaceLineEndings("\n").Replace("\n", "\\n"),
            body,
        };
    }

    [Theory]
    [MemberData(nameof(Spellings))]
    public void A_key_is_read_as_the_pem_as_the_pem_on_one_line_or_as_its_body_alone(string privateKey)
    {
        using var key = ApnsKey.TryImport(privateKey);

        Assert.NotNull(key);
        var data = "signed"u8.ToArray();
        Assert.True(key.VerifyData(data, key.SignData(data, HashAlgorithmName.SHA256), HashAlgorithmName.SHA256));
    }

    [Fact]
    public void Each_spelling_of_one_key_is_the_same_key()
    {
        using var original = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = original.ExportPkcs8PrivateKeyPem();
        var data = "signed"u8.ToArray();

        using var imported = ApnsKey.TryImport(pem.ReplaceLineEndings("\n").Replace("\n", "\\n"));

        Assert.NotNull(imported);
        Assert.True(original.VerifyData(data, imported.SignData(data, HashAlgorithmName.SHA256), HashAlgorithmName.SHA256));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a key")]
    [InlineData("-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----")]
    public void Anything_else_is_not_a_key(string privateKey) => Assert.Null(ApnsKey.TryImport(privateKey));

    [Fact]
    public void A_key_on_another_curve_is_not_an_apns_key()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);

        Assert.Null(ApnsKey.TryImport(p384.ExportPkcs8PrivateKeyPem()));
    }
}

public class ApnsOptionsValidatorTests
{
    private static readonly ApnsOptionsValidator Validator = new();

    [Fact]
    public void A_server_with_no_apns_settings_starts_with_the_apps_notifications_off()
    {
        var options = new ApnsOptions();

        Assert.True(Validator.Validate(null, options).Succeeded);
        Assert.False(options.IsConfigured);
    }

    [Fact]
    public void A_complete_set_is_configured()
    {
        var options = new ApnsOptions { TeamId = "TEAM123456", KeyId = "KEY1234567", PrivateKey = TestPush.NewKeyPem() };

        Assert.True(Validator.Validate(null, options).Succeeded);
        Assert.True(options.IsConfigured);
    }

    [Theory]
    [InlineData("TEAM123456", "", "", "Apns:KeyId")]
    [InlineData("", "KEY1234567", "", "Apns:TeamId")]
    [InlineData("TEAM123456", "KEY1234567", "", "Apns:PrivateKey")]
    public void A_half_filled_set_fails_startup_naming_what_is_missing(string teamId, string keyId, string privateKey, string named)
    {
        var result = Validator.Validate(null, new ApnsOptions { TeamId = teamId, KeyId = keyId, PrivateKey = privateKey });

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, failure => failure.StartsWith(named, StringComparison.Ordinal));
    }

    [Fact]
    public void An_unreadable_key_fails_startup_without_repeating_what_was_pasted()
    {
        var result = Validator.Validate(null, new ApnsOptions { TeamId = "TEAM123456", KeyId = "KEY1234567", PrivateKey = "c2VjcmV0LW5vdC1hLWtleQ==" });

        Assert.True(result.Failed);
        Assert.DoesNotContain("c2VjcmV0", result.FailureMessage);
    }

    [Fact]
    public void A_bundle_id_passed_through_empty_falls_back_to_the_apps_own()
    {
        Assert.Equal("com.musichoarder.app", new ApnsOptions { BundleId = " " }.Topic);
        Assert.Equal("com.example.fork", new ApnsOptions { BundleId = "com.example.fork" }.Topic);
    }
}
