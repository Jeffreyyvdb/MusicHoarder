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
    private readonly IOptionsMonitor<AuthOptions> _authOptions;
    private readonly IMagicLinkSender _fallback;
    private readonly ILogger<ResendMagicLinkSender> _logger;

    public ResendMagicLinkSender(
        HttpClient http,
        IOptionsMonitor<ResendOptions> options,
        IOptionsMonitor<AuthOptions> authOptions,
        ConsoleMagicLinkSender fallback,
        ILogger<ResendMagicLinkSender> logger)
    {
        _http = http;
        _options = options;
        _authOptions = authOptions;
        _fallback = fallback;
        _logger = logger;
    }

    public bool IsConsoleFallback => !_options.CurrentValue.CanSend;

    public async Task<LinkDelivery> SendAsync(User user, string magicLinkUrl, CancellationToken ct = default)
    {
        var opts = _options.CurrentValue;
        if (user.Role == UserRole.Demo || !opts.CanSend)
        {
            _logger.LogDebug("Skipping Resend (demo user or no API key); using console fallback.");
            return await _fallback.SendAsync(user, magicLinkUrl, ct);
        }

        var minutes = _authOptions.CurrentValue.MagicLinkTtlMinutes;
        var payload = new
        {
            from = opts.FromAddress,
            to = new[] { user.Email },
            subject = "Your MusicHoarder sign-in link",
            text = $"Click to sign in:\n\n{magicLinkUrl}\n\nThis link expires in {minutes} {(minutes == 1 ? "minute" : "minutes")} and can only be used once.",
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
        return LinkDelivery.Email;
    }

    public async Task<LinkDelivery> SendInviteAsync(User inviter, string inviteeEmail, string inviteUrl, CancellationToken ct = default)
    {
        // Only the owner can mint invites (RequireAdmin on the endpoint), so no demo
        // short-circuit is needed here — the inviter is never the demo account.
        var opts = _options.CurrentValue;
        if (!opts.CanSend)
        {
            return await _fallback.SendInviteAsync(inviter, inviteeEmail, inviteUrl, ct);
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
        return LinkDelivery.Email;
    }

    public async Task<LinkDelivery> SendAccountDeletedAsync(Guid userId, string email, CancellationToken ct = default)
    {
        var opts = _options.CurrentValue;
        if (!opts.CanSend)
        {
            return await _fallback.SendAccountDeletedAsync(userId, email, ct);
        }

        var payload = new
        {
            from = opts.FromAddress,
            to = new[] { email },
            subject = "Your MusicHoarder account has been deleted",
            text = "Your MusicHoarder account and its data have been deleted: your email address and name, " +
                   "ways to sign in, likes, play history, playlists, requests, share links, messages and " +
                   "connected services.\n\n" +
                   "The music files stay on the server, because other people's libraries can use the same files. " +
                   "So does a list of the songs that were in your library, without your name or email address.\n\n" +
                   "This cannot be undone. If you are invited again, you start with a new, empty account.",
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.resend.com/emails")
        {
            Content = JsonContent.Create(payload),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", opts.ApiKey);

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // Not the body: Resend can repeat the address in it, and nothing here may keep that.
            throw new InvalidOperationException($"Resend account-deleted send failed: {(int)response.StatusCode}");
        }
        return LinkDelivery.Email;
    }
}
