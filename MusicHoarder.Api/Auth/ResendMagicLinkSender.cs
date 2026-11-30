using System.Net.Http.Json;
using Microsoft.Extensions.Options;

namespace MusicHoarder.Api.Auth;

/// <summary>
/// Posts a plain-text email to Resend's REST API. Demo accounts never trigger a real send
/// — that path falls back to the console logger so a stranger typing the demo email can't
/// burn through your Resend quota. Without an API key every send goes to the console logger too;
/// the key is read on each send, so one saved at runtime takes effect at once.
/// </summary>
public sealed class ResendMagicLinkSender : IMagicLinkSender
{
    private readonly HttpClient _http;
    private readonly IOptionsMonitor<ResendOptions> _options;
    private readonly IMagicLinkSender _fallback;
    private readonly ILogger<ResendMagicLinkSender> _logger;

    public ResendMagicLinkSender(
        HttpClient http,
        IOptionsMonitor<ResendOptions> options,
        ConsoleMagicLinkSender fallback,
        ILogger<ResendMagicLinkSender> logger)
    {
        _http = http;
        _options = options;
        _fallback = fallback;
        _logger = logger;
    }

    public bool IsConsoleFallback => string.IsNullOrWhiteSpace(_options.CurrentValue.ApiKey);

    public async Task SendAsync(User user, string magicLinkUrl, CancellationToken ct = default)
    {
        var opts = _options.CurrentValue;
        if (user.Role == UserRole.Demo || string.IsNullOrWhiteSpace(opts.ApiKey))
        {
            _logger.LogDebug("Skipping Resend (demo user or no API key); using console fallback.");
            await _fallback.SendAsync(user, magicLinkUrl, ct);
            return;
        }

        var payload = new
        {
            from = opts.FromAddress,
            to = new[] { user.Email },
            subject = "Your MusicHoarder sign-in link",
            text = $"Click to sign in:\n\n{magicLinkUrl}\n\nThis link expires in 15 minutes and can only be used once.",
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.resend.com/emails")
        {
            Content = JsonContent.Create(payload),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", opts.ApiKey);

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            _logger.LogError("Resend send failed {Status}: {Body}", (int)response.StatusCode, body);
            throw new InvalidOperationException($"Resend send failed: {(int)response.StatusCode}");
        }
    }

    public async Task SendInviteAsync(User inviter, string inviteeEmail, string inviteUrl, CancellationToken ct = default)
    {
        // Only the owner can mint invites (RequireAdmin on the endpoint), so no demo
        // short-circuit is needed here — the inviter is never the demo account.
        var opts = _options.CurrentValue;
        if (string.IsNullOrWhiteSpace(opts.ApiKey))
        {
            await _fallback.SendInviteAsync(inviter, inviteeEmail, inviteUrl, ct);
            return;
        }

        var inviterName = string.IsNullOrWhiteSpace(inviter.DisplayName) ? "A MusicHoarder user" : inviter.DisplayName;
        var payload = new
        {
            from = opts.FromAddress,
            to = new[] { inviteeEmail },
            subject = $"{inviterName} invited you to their MusicHoarder library",
            text = $"{inviterName} wants to share music with you on MusicHoarder.\n\n" +
                   $"Open this link to create your account:\n\n{inviteUrl}\n\n" +
                   "The link can only be used once and expires — if it has, ask for a new one.",
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.resend.com/emails")
        {
            Content = JsonContent.Create(payload),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", opts.ApiKey);

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            _logger.LogError("Resend invite send failed {Status}: {Body}", (int)response.StatusCode, body);
            throw new InvalidOperationException($"Resend invite send failed: {(int)response.StatusCode}");
        }
    }
}
