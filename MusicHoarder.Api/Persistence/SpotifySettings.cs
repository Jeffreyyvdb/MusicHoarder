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

    public DateTime? ConnectedAtUtc { get; set; }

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
        GrantedScopes = scope;
        AccessToken = accessToken;
        RefreshToken = refreshToken;
        TokenExpiresAtUtc = DateTime.UtcNow.AddSeconds(expiresInSeconds);
        ConnectedAtUtc ??= DateTime.UtcNow;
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

    public void ClearTokens()
    {
        AccessToken = null;
        RefreshToken = null;
        TokenExpiresAtUtc = null;
        ConnectedAtUtc = null;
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
