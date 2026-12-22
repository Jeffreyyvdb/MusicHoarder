using System.ComponentModel.DataAnnotations;

namespace MusicHoarder.Api.Persistence;

public class SpotifySettings
{
    [Key]
    public int Id { get; set; }

    /// <summary>
    /// Owner of this row. The pre-migration code treated <c>SpotifySettings</c> as a single row;
    /// now there is one row per user.
    /// </summary>
    public Guid OwnerUserId { get; set; }

    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }

    public string? AccessToken { get; set; }

    public string? RefreshToken { get; set; }

    public DateTime? TokenExpiresAtUtc { get; set; }

    /// <summary>
    /// When this connection was made, for display. On a row last connected before <see cref="AuthorizedAtUtc"/>
    /// existed it can be the date of an earlier authorization, so never derive an expiry from it.
    /// </summary>
    public DateTime? ConnectedAtUtc { get; set; }

    /// <summary>
    /// When the user last authorized the app, which is what Spotify counts a login's lifetime from.
    /// Null when that moment was never recorded; the expiry is then unknown.
    /// </summary>
    public DateTime? AuthorizedAtUtc { get; set; }

    /// <summary>
    /// When Spotify refused this connection's refresh token for good. The tokens are gone and only a new
    /// authorization brings the connection back; what was synced stays, unlike after a disconnect.
    /// </summary>
    public DateTime? ReconnectNeededSinceUtc { get; set; }

    public bool ReconnectNeeded => ReconnectNeededSinceUtc.HasValue;

    /// <summary>
    /// Spotify ends a login this long after the user's authorization, however often it is refreshed:
    /// https://developer.spotify.com/documentation/web-api/tutorials/refreshing-tokens
    /// </summary>
    public static readonly TimeSpan LoginLifetime = TimeSpan.FromDays(180);

    private static readonly TimeSpan LoginExpiryWarning = TimeSpan.FromDays(14);

    /// <summary>
    /// The expected end of a working login, or null when unknown. Good for a warning only: the login has
    /// ended when Spotify refuses it (<see cref="ReconnectNeeded"/>), not when this date passes.
    /// </summary>
    public DateTime? LoginExpiresAtUtc => IsConnected ? AuthorizedAtUtc + LoginLifetime : null;

    public bool LoginExpiresSoon => LoginExpiresAtUtc - DateTime.UtcNow <= LoginExpiryWarning;

    public bool IsConnected =>
        !string.IsNullOrWhiteSpace(AccessToken)
        && !string.IsNullOrWhiteSpace(RefreshToken);

    /// <summary>
    /// Scopes Spotify granted at the last connect (space separated), as its token response reported them.
    /// Null on a connection made before the scope was recorded: it holds only the scopes the app asked for
    /// then, so it has to reconnect to gain a new one.
    /// </summary>
    public string? GrantedScopes { get; set; }

    public bool HasScope(string scope) =>
        GrantedScopes?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(scope, StringComparer.Ordinal) == true;

    public bool CanSaveLikes => IsConnected && HasScope(Spotify.SpotifyOAuthService.LibraryModifyScope);

    public bool HasCredentials =>
        !string.IsNullOrWhiteSpace(ClientId)
        && !string.IsNullOrWhiteSpace(ClientSecret);

    public bool IsTokenExpiringSoon(TimeSpan buffer) =>
        TokenExpiresAtUtc.HasValue && TokenExpiresAtUtc.Value - DateTime.UtcNow <= buffer;

    public void StoreTokens(string accessToken, string refreshToken, int expiresInSeconds, string? scope = null)
    {
        var now = DateTime.UtcNow;
        GrantedScopes = scope;
        AccessToken = accessToken;
        RefreshToken = refreshToken;
        TokenExpiresAtUtc = now.AddSeconds(expiresInSeconds);
        ConnectedAtUtc = now;
        AuthorizedAtUtc = now;
        ReconnectNeededSinceUtc = null;
    }

    public void UpdateAccessToken(string accessToken, int expiresInSeconds, string? newRefreshToken = null, string? scope = null)
    {
        if (!string.IsNullOrWhiteSpace(scope))
            GrantedScopes = scope;
        AccessToken = accessToken;
        TokenExpiresAtUtc = DateTime.UtcNow.AddSeconds(expiresInSeconds);
        if (!string.IsNullOrWhiteSpace(newRefreshToken))
            RefreshToken = newRefreshToken;
    }

    /// <summary>Drops a login Spotify has ended, keeping everything that was synced through it.</summary>
    public void MarkReconnectNeeded()
    {
        AccessToken = null;
        RefreshToken = null;
        TokenExpiresAtUtc = null;
        ReconnectNeededSinceUtc = DateTime.UtcNow;
    }

    public void ClearTokens()
    {
        AccessToken = null;
        RefreshToken = null;
        TokenExpiresAtUtc = null;
        ConnectedAtUtc = null;
        AuthorizedAtUtc = null;
        ReconnectNeededSinceUtc = null;
        GrantedScopes = null;
        SpotifyLikedMatchStatsUpdatedAtUtc = null;
        SpotifyLikedMatchTotal = null;
        SpotifyLikedMatchInLibrary = null;
        SpotifyLikedMatchPossible = null;
        SpotifyLikedMatchNotInLibrary = null;
    }

    /// <summary>Last full liked-songs library match sync (background).</summary>
    public DateTime? SpotifyLikedMatchStatsUpdatedAtUtc { get; set; }

    public int? SpotifyLikedMatchTotal { get; set; }
    public int? SpotifyLikedMatchInLibrary { get; set; }
    public int? SpotifyLikedMatchPossible { get; set; }
    public int? SpotifyLikedMatchNotInLibrary { get; set; }
}
