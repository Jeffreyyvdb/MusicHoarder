namespace MusicHoarder.Api.Spotify;

public interface ISpotifyOAuthService
{
    Task<SpotifyConnectResult> GetAuthorizationUrlAsync(string redirectUri, string? returnOrigin = null, CancellationToken ct = default);
    Task<SpotifyTokenResult> ExchangeCodeAsync(string code, string redirectUri, CancellationToken ct = default);
    Task<SpotifyTokenResult> RefreshAccessTokenAsync(CancellationToken ct = default);
    Task<SpotifyStatusResult> GetStatusAsync(CancellationToken ct = default);
    Task DisconnectAsync(CancellationToken ct = default);
    Task SaveCredentialsAsync(string clientId, string clientSecret, CancellationToken ct = default);
    Task<SpotifyCredentialsResult> GetCredentialsAsync(CancellationToken ct = default);
    /// <summary>Refreshes the token when it is about to expire. Fails only when a needed refresh did.</summary>
    Task<SpotifyTokenResult> EnsureValidTokenAsync(CancellationToken ct = default);
}

public record SpotifyConnectResult(string AuthorizationUrl, string State);

public record SpotifyTokenResult(bool Success, string? Error = null);

/// <param name="ReconnectNeeded">Spotify ended the login; only a new authorization brings it back.</param>
/// <param name="LoginExpiresAt">When Spotify is expected to end a working login; null when that is unknown.</param>
public record SpotifyStatusResult(
    bool Connected,
    DateTime? ConnectedAt,
    bool HasCredentials,
    bool TokenExpired,
    bool CanSaveLikes = false,
    bool ReconnectNeeded = false,
    DateTime? LoginExpiresAt = null,
    bool LoginExpiresSoon = false);

public record SpotifyCredentialsResult(string? ClientId, bool HasClientSecret);
