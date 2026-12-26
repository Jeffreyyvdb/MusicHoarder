using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Spotify;

public class SpotifyOAuthService(
    IServiceScopeFactory scopeFactory,
    HttpClient httpClient,
    IOwnerLookupService ownerLookup,
    IOptions<SpotifyOptions> spotifyOptions,
    ILogger<SpotifyOAuthService> logger) : ISpotifyOAuthService
{
    public const string LibraryModifyScope = "user-library-modify";

    public static IReadOnlyList<string> Scopes { get; } =
    [
        "user-library-read",
        LibraryModifyScope,
        "playlist-read-private",
        "playlist-read-collaborative"
    ];

    private const string AuthorizeUrl = "https://accounts.spotify.com/authorize";
    private const string TokenUrl = "https://accounts.spotify.com/api/token";
    private static readonly TimeSpan RefreshBuffer = TimeSpan.FromMinutes(5);

    // One refresh at a time: Spotify may replace the refresh token, and a second request still carrying the
    // old one would be refused as invalid_grant and read as the end of a working login.
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    // Makes each read-check-write of the settings row whole against this service's other writes.
    private readonly SemaphoreSlim _settingsWriteGate = new(1, 1);

    public async Task<SpotifyConnectResult> GetAuthorizationUrlAsync(string redirectUri, string? returnOrigin = null, CancellationToken ct = default)
    {
        var settings = await ReadSettingsAsync(ct);
        var (clientId, clientSecret) = SpotifyAppCredentialsResolver.Resolve(settings, spotifyOptions.Value);

        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            throw new InvalidOperationException("Spotify ClientId and ClientSecret must be configured before connecting.");

        // The signed state carries the originating env's origin so the prod relay can bounce the browser back to
        // complete the exchange here, and so the callback can reject any state it did not issue.
        var options = spotifyOptions.Value;
        var origin = returnOrigin?.Trim().TrimEnd('/') ?? string.Empty;
        if (!string.IsNullOrEmpty(options.OAuthStateSigningKey) && origin.Length == 0)
            logger.LogWarning(
                "Spotify OAuthStateSigningKey is set but returnOrigin is empty (Frontend:PublicBaseUrl likely unset), so " +
                "the relay and the callback will reject the state. Check the frontend base URL config.");

        var state = SpotifyOAuthStateProtector.Create(origin, SpotifyOAuthStateProtector.SigningKeyFor(options));
        var scopeString = string.Join(" ", Scopes);

        var url = $"{AuthorizeUrl}" +
                  $"?client_id={Uri.EscapeDataString(clientId)}" +
                  $"&response_type=code" +
                  $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
                  $"&scope={Uri.EscapeDataString(scopeString)}" +
                  $"&state={Uri.EscapeDataString(state)}" +
                  $"&show_dialog=true";

        return new SpotifyConnectResult(url, state);
    }

    public async Task<SpotifyTokenResult> ExchangeCodeAsync(string code, string redirectUri, CancellationToken ct = default)
    {
        var settings = await ReadSettingsAsync(ct);

        return await SendTokenRequestAsync(
            settings,
            new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = redirectUri,
            },
            operation: "token exchange",
            onHttpErrorAsync: (statusCode, body) =>
                Task.FromResult(DescribeTokenError(statusCode, body, "Token exchange failed")),
            parseErrorMessage: "Failed to parse token response.",
            unexpectedErrorMessage: "An error occurred during token exchange.",
            onSuccessAsync: async tokenResponse =>
            {
                await MutateSettingsAsync(s =>
                    s.StoreTokens(tokenResponse.AccessToken, tokenResponse.RefreshToken!, tokenResponse.ExpiresIn, tokenResponse.Scope), ct);

                logger.LogInformation("Spotify OAuth tokens stored successfully");

                RunInitialLibraryMatchSyncAfterConnect();
            },
            ct);
    }

    public Task<SpotifyTokenResult> RefreshAccessTokenAsync(CancellationToken ct = default) =>
        RefreshAsync(onlyIfExpiring: false, ct);

    private async Task<SpotifyTokenResult> RefreshAsync(bool onlyIfExpiring, CancellationToken ct)
    {
        await _refreshGate.WaitAsync(ct);

        // From here a caller that gives up only stops waiting. Spotify may already have replaced the refresh
        // token, and dropping its answer would leave the old one stored, to be refused as an ended login.
        return await RefreshAndReleaseGateAsync(onlyIfExpiring).WaitAsync(ct);
    }

    private async Task<SpotifyTokenResult> RefreshAndReleaseGateAsync(bool onlyIfExpiring)
    {
        try
        {
            return await RefreshStoredTokenAsync(onlyIfExpiring, CancellationToken.None);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task<SpotifyTokenResult> RefreshStoredTokenAsync(bool onlyIfExpiring, CancellationToken ct)
    {
        var settings = await ReadSettingsAsync(ct);
        var sentRefreshToken = settings.RefreshToken;

        if (string.IsNullOrWhiteSpace(sentRefreshToken))
            return new SpotifyTokenResult(false, "No refresh token available.");

        // Another caller refreshed while this one waited for its turn.
        if (onlyIfExpiring && !settings.IsTokenExpiringSoon(RefreshBuffer))
            return new SpotifyTokenResult(true);

        return await SendTokenRequestAsync(
            settings,
            new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = sentRefreshToken,
            },
            operation: "token refresh",
            onHttpErrorAsync: async (statusCode, body) =>
            {
                if (statusCode != HttpStatusCode.BadRequest || ReadTokenError(body).Error != "invalid_grant")
                    return $"Token refresh failed: {statusCode}";

                await MutateLoginAsync(sentRefreshToken, s =>
                {
                    s.MarkReconnectNeeded();
                    logger.LogWarning("Spotify ended this login; syncing is stopped until the user reconnects");
                }, ct);
                return "Spotify ended this login. Reconnect Spotify.";
            },
            parseErrorMessage: "Failed to parse refresh token response.",
            unexpectedErrorMessage: "An error occurred during token refresh.",
            onSuccessAsync: async tokenResponse =>
            {
                await MutateLoginAsync(sentRefreshToken, s =>
                    s.UpdateAccessToken(tokenResponse.AccessToken, tokenResponse.ExpiresIn, tokenResponse.RefreshToken, tokenResponse.Scope), ct);

                logger.LogInformation("Spotify access token refreshed successfully");
            },
            ct);
    }

    private async Task<SpotifyTokenResult> SendTokenRequestAsync(
        SpotifySettings settings,
        Dictionary<string, string> formParameters,
        string operation,
        Func<HttpStatusCode, string, Task<string>> onHttpErrorAsync,
        string parseErrorMessage,
        string unexpectedErrorMessage,
        Func<SpotifyTokenResponse, Task> onSuccessAsync,
        CancellationToken ct)
    {
        var (clientId, clientSecret) = SpotifyAppCredentialsResolver.Resolve(settings, spotifyOptions.Value);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            return new SpotifyTokenResult(false, "Spotify credentials not configured.");

        using var requestBody = new FormUrlEncodedContent(formParameters);
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl)
        {
            Content = requestBody,
            Headers =
            {
                Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}")))
            }
        };

        try
        {
            using var response = await httpClient.SendAsync(request, ct);
            var json = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogError("Spotify {Operation} failed: {StatusCode} {Body}", operation, response.StatusCode, json);
                return new SpotifyTokenResult(false, await onHttpErrorAsync(response.StatusCode, json));
            }

            var tokenResponse = JsonSerializer.Deserialize<SpotifyTokenResponse>(json);
            if (tokenResponse is null)
                return new SpotifyTokenResult(false, parseErrorMessage);

            await onSuccessAsync(tokenResponse);
            return new SpotifyTokenResult(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error during Spotify {Operation}", operation);
            return new SpotifyTokenResult(false, unexpectedErrorMessage);
        }
    }

    public async Task<SpotifyStatusResult> GetStatusAsync(CancellationToken ct = default)
    {
        var settings = await ReadSettingsAsync(ct);
        var tokenExpired = settings.IsConnected && settings.TokenExpiresAtUtc.HasValue
            && settings.TokenExpiresAtUtc.Value <= DateTime.UtcNow;

        return new SpotifyStatusResult(
            settings.IsConnected,
            settings.ConnectedAtUtc,
            SpotifyAppCredentialsResolver.HasAppCredentials(settings, spotifyOptions.Value),
            tokenExpired,
            settings.CanSaveLikes,
            settings.ReconnectNeeded,
            settings.LoginExpiresAtUtc,
            settings.LoginExpiresSoon);
    }

    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        await MutateSettingsAsync(s => s.ClearTokens(), ct);

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var ownerId = ownerLookup.OwnerUserId;
        var rows = await db.SpotifyTrackLibraryMatches
            .IgnoreQueryFilters()
            .Where(r => r.OwnerUserId == ownerId)
            .ToListAsync(ct);
        if (rows.Count > 0)
        {
            db.SpotifyTrackLibraryMatches.RemoveRange(rows);
            await db.SaveChangesAsync(ct);
        }

        logger.LogInformation("Spotify account disconnected");
    }

    public async Task SaveCredentialsAsync(string clientId, string clientSecret, CancellationToken ct = default)
    {
        await MutateSettingsAsync(s =>
        {
            s.ClientId = clientId;
            s.ClientSecret = clientSecret;
        }, ct);

        logger.LogInformation("Spotify credentials saved");
    }

    public async Task<SpotifyCredentialsResult> GetCredentialsAsync(CancellationToken ct = default)
    {
        var settings = await ReadSettingsAsync(ct);
        var (clientId, clientSecret) = SpotifyAppCredentialsResolver.Resolve(settings, spotifyOptions.Value);
        return new SpotifyCredentialsResult(clientId, !string.IsNullOrWhiteSpace(clientSecret));
    }

    public async Task<SpotifyTokenResult> EnsureValidTokenAsync(CancellationToken ct = default)
    {
        var settings = await ReadSettingsAsync(ct);

        if (!settings.IsConnected || !settings.IsTokenExpiringSoon(RefreshBuffer))
            return new SpotifyTokenResult(true);

        logger.LogInformation("Spotify token expiring soon, refreshing...");
        return await RefreshAsync(onlyIfExpiring: true, ct);
    }

    private async Task<SpotifySettings> ReadSettingsAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var ownerId = ownerLookup.OwnerUserId;

        // Spotify is owner-only in this deployment (RequireAdmin on the endpoints + background
        // services pin to the owner row). Bypass the per-user query filter so this works from
        // hosted services that have no HTTP context.
        var settings = await db.SpotifySettings
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.OwnerUserId == ownerId, ct);
        if (settings is not null) return settings;

        settings = new SpotifySettings { OwnerUserId = ownerId };
        db.SpotifySettings.Add(settings);
        await db.SaveChangesAsync(ct);

        return settings;
    }

    private void RunInitialLibraryMatchSyncAfterConnect()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
                using var scope = scopeFactory.CreateScope();
                var sync = scope.ServiceProvider.GetRequiredService<ISpotifyLibraryComparisonService>();
                await sync.SyncLikedSongsMatchesAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Initial Spotify liked-song library match sync after connect failed (will retry on background interval)");
            }
        });
    }

    /// <summary>
    /// Applies Spotify's answer about <paramref name="refreshToken"/>, unless the user reconnected or
    /// disconnected while it was on its way: it then says nothing about the login stored now.
    /// </summary>
    private Task MutateLoginAsync(string refreshToken, Action<SpotifySettings> mutate, CancellationToken ct) =>
        MutateSettingsAsync(s =>
        {
            if (s.RefreshToken == refreshToken)
                mutate(s);
        }, ct);

    private async Task MutateSettingsAsync(Action<SpotifySettings> mutate, CancellationToken ct)
    {
        await _settingsWriteGate.WaitAsync(ct);
        try
        {
            await MutateSettingsCoreAsync(mutate, ct);
        }
        finally
        {
            _settingsWriteGate.Release();
        }
    }

    private async Task MutateSettingsCoreAsync(Action<SpotifySettings> mutate, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var ownerId = ownerLookup.OwnerUserId;

        var settings = await db.SpotifySettings
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(s => s.OwnerUserId == ownerId, ct);
        if (settings is null)
        {
            settings = new SpotifySettings { OwnerUserId = ownerId };
            db.SpotifySettings.Add(settings);
        }

        mutate(settings);
        await db.SaveChangesAsync(ct);
    }

    private static string DescribeTokenError(HttpStatusCode statusCode, string body, string fallback)
    {
        // Surface Spotify's own reason so the caller (and the frontend banner) shows what actually went wrong
        // (e.g. invalid_client, invalid_grant) instead of a generic message.
        var (error, description) = ReadTokenError(body);
        if (!string.IsNullOrWhiteSpace(error) && !string.IsNullOrWhiteSpace(description))
            return $"{error}: {description}";
        if (!string.IsNullOrWhiteSpace(error))
            return error;
        if (!string.IsNullOrWhiteSpace(description))
            return description;

        return $"{fallback}: {(int)statusCode} {statusCode}";
    }

    /// <summary>
    /// Spotify's token endpoint answers a failure with {"error":"...","error_description":"..."}. Both are
    /// null for any other body, such as a proxy's error page.
    /// </summary>
    private static (string? Error, string? Description) ReadTokenError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return (Text("error"), Text("error_description"));

            string? Text(string name) =>
                doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }
}
