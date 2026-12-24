using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Spotify;

public class SpotifySettingsTests
{
    [Fact]
    public void IsTokenExpiringSoon_WithinBuffer_ReturnsTrue()
    {
        var settings = new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            TokenExpiresAtUtc = DateTime.UtcNow.AddMinutes(3),
        };

        Assert.True(settings.IsTokenExpiringSoon(TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void StoreTokens_OnAReconnect_RecordsTheNewAuthorizationTime()
    {
        var settings = new SpotifySettings { ConnectedAtUtc = DateTime.UtcNow.AddMonths(-7) };
        var before = DateTime.UtcNow;

        settings.StoreTokens("access", "refresh", 3600);

        Assert.True(settings.ConnectedAtUtc >= before);
        Assert.Equal(settings.ConnectedAtUtc, settings.AuthorizedAtUtc);
    }

    [Fact]
    public void UpdateAccessToken_WithARotatedRefreshToken_DoesNotExtendTheLogin()
    {
        var settings = new SpotifySettings();
        settings.StoreTokens("access", "refresh", 3600);
        settings.AuthorizedAtUtc = DateTime.UtcNow.AddDays(-90);
        var expires = settings.LoginExpiresAtUtc;

        settings.UpdateAccessToken("new-access", 3600, "new-refresh");

        Assert.NotNull(expires);
        Assert.Equal(expires, settings.LoginExpiresAtUtc);
    }
}
