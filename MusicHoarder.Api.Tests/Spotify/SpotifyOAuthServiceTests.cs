using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Spotify;

public class SpotifyOAuthServiceTests
{
    [Fact]
    public async Task GetAuthorizationUrl_WithCredentials_ReturnsValidUrl()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            ClientId = "test-client-id",
            ClientSecret = "test-client-secret",
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);

        var result = await service.GetAuthorizationUrlAsync("http://localhost/callback");

        Assert.Contains("https://accounts.spotify.com/authorize", result.AuthorizationUrl);
        Assert.Contains("client_id=test-client-id", result.AuthorizationUrl);
        Assert.Contains("redirect_uri=http", result.AuthorizationUrl);
        Assert.Contains("user-library-read", result.AuthorizationUrl);
        Assert.Contains("playlist-read-private", result.AuthorizationUrl);
        Assert.Contains("playlist-read-collaborative", result.AuthorizationUrl);
        Assert.Contains("response_type=code", result.AuthorizationUrl);
        Assert.NotEmpty(result.State);
    }

    [Fact]
    public async Task GetAuthorizationUrl_WithSigningKeyAndReturnOrigin_EmitsSignedState()
    {
        await using var db = CreateDb();
        var spotifyOpts = Microsoft.Extensions.Options.Options.Create(new SpotifyOptions
        {
            ClientId = "id",
            ClientSecret = "secret",
            OAuthRelayUrl = "https://prod.example/api/spotify/relay",
            OAuthStateSigningKey = "unit-test-signing-key",
        });
        var service = CreateService(db, spotifyOptions: spotifyOpts);

        var result = await service.GetAuthorizationUrlAsync(
            "https://prod.example/api/spotify/relay", "https://localhost:65284");

        Assert.True(SpotifyOAuthStateProtector.TryValidate(
            result.State, "unit-test-signing-key", TimeSpan.FromMinutes(10), out var origin));
        Assert.Equal("https://localhost:65284", origin);
    }

    [Fact]
    public async Task GetAuthorizationUrl_WithoutSigningKey_SignsStateWithTheProcessKey()
    {
        await using var db = CreateDb();
        var options = new SpotifyOptions { ClientId = "id", ClientSecret = "secret" };
        var service = CreateService(db, spotifyOptions: Microsoft.Extensions.Options.Options.Create(options));

        var withOrigin = await service.GetAuthorizationUrlAsync("http://localhost/callback", "https://localhost:65284/");
        var withoutOrigin = await service.GetAuthorizationUrlAsync("http://localhost/callback");

        var key = SpotifyOAuthStateProtector.SigningKeyFor(options);
        Assert.True(SpotifyOAuthStateProtector.TryValidate(withOrigin.State, key, TimeSpan.FromMinutes(10), out var origin));
        Assert.Equal("https://localhost:65284", origin);
        Assert.True(SpotifyOAuthStateProtector.TryValidate(withoutOrigin.State, key, TimeSpan.FromMinutes(10), out var noOrigin));
        Assert.Equal("", noOrigin);
    }

    [Fact]
    public async Task GetAuthorizationUrl_WithoutCredentials_ThrowsInvalidOperationException()
    {
        await using var db = CreateDb();
        var service = CreateService(db, spotifyOptions: Microsoft.Extensions.Options.Options.Create(new SpotifyOptions()));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.GetAuthorizationUrlAsync("http://localhost/callback"));
    }

    [Fact]
    public async Task GetAuthorizationUrl_WithCredentialsFromConfig_WhenDbHasNoSecrets_ReturnsValidUrl()
    {
        await using var db = CreateDb();
        var spotifyOpts = Microsoft.Extensions.Options.Options.Create(new SpotifyOptions
        {
            ClientId = "from-config-id",
            ClientSecret = "from-config-secret",
        });
        var service = CreateService(db, spotifyOptions: spotifyOpts);

        var result = await service.GetAuthorizationUrlAsync("http://localhost/callback");

        Assert.Contains("client_id=from-config-id", result.AuthorizationUrl);
    }

    [Fact]
    public async Task GetStatus_NoSettings_ReturnsDisconnected()
    {
        await using var db = CreateDb();
        var service = CreateService(db);

        var status = await service.GetStatusAsync();

        Assert.False(status.Connected);
        Assert.Null(status.ConnectedAt);
        Assert.False(status.HasCredentials);
        Assert.False(status.TokenExpired);
    }

    [Fact]
    public async Task GetStatus_Connected_ReturnsCorrectState()
    {
        await using var db = CreateDb();
        var connectedAt = DateTime.UtcNow.AddHours(-1);
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            ClientId = "client-id",
            ClientSecret = "client-secret",
            AccessToken = "access-token",
            RefreshToken = "refresh-token",
            TokenExpiresAtUtc = DateTime.UtcNow.AddHours(1),
            ConnectedAtUtc = connectedAt,
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var status = await service.GetStatusAsync();

        Assert.True(status.Connected);
        Assert.Equal(connectedAt, status.ConnectedAt);
        Assert.True(status.HasCredentials);
        Assert.False(status.TokenExpired);
    }

    [Fact]
    public async Task GetStatus_ExpiredToken_ReturnsTokenExpired()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            ClientId = "client-id",
            ClientSecret = "client-secret",
            AccessToken = "access-token",
            RefreshToken = "refresh-token",
            TokenExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5),
            ConnectedAtUtc = DateTime.UtcNow.AddHours(-1),
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var status = await service.GetStatusAsync();

        Assert.True(status.Connected);
        Assert.True(status.TokenExpired);
    }

    [Fact]
    public async Task Disconnect_ClearsTokens()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            ClientId = "client-id",
            ClientSecret = "client-secret",
            AccessToken = "access-token",
            RefreshToken = "refresh-token",
            TokenExpiresAtUtc = DateTime.UtcNow.AddHours(1),
            ConnectedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        await service.DisconnectAsync();

        var settings = await db.SpotifySettings.FirstAsync();
        Assert.Null(settings.AccessToken);
        Assert.Null(settings.RefreshToken);
        Assert.Null(settings.TokenExpiresAtUtc);
        Assert.Null(settings.ConnectedAtUtc);
        Assert.Equal("client-id", settings.ClientId);
        Assert.Equal("client-secret", settings.ClientSecret);
    }

    [Fact]
    public async Task SaveCredentials_StoresValues()
    {
        await using var db = CreateDb();
        var service = CreateService(db);

        await service.SaveCredentialsAsync("my-client-id", "my-client-secret");

        var settings = await db.SpotifySettings.FirstAsync();
        Assert.Equal("my-client-id", settings.ClientId);
        Assert.Equal("my-client-secret", settings.ClientSecret);
    }

    [Fact]
    public async Task SaveCredentials_UpdatesExisting()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            ClientId = "old-id",
            ClientSecret = "old-secret",
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        await service.SaveCredentialsAsync("new-id", "new-secret");

        var settings = await db.SpotifySettings.FirstAsync();
        Assert.Equal("new-id", settings.ClientId);
        Assert.Equal("new-secret", settings.ClientSecret);
    }

    [Fact]
    public async Task GetCredentials_ReturnsCorrectValues()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            ClientId = "my-client-id",
            ClientSecret = "my-secret",
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.GetCredentialsAsync();

        Assert.Equal("my-client-id", result.ClientId);
        Assert.True(result.HasClientSecret);
    }

    [Fact]
    public async Task GetCredentials_NoSettings_ReturnsEmpty()
    {
        await using var db = CreateDb();
        var service = CreateService(db);

        var result = await service.GetCredentialsAsync();

        Assert.Null(result.ClientId);
        Assert.False(result.HasClientSecret);
    }

    [Fact]
    public async Task ExchangeCode_WithoutCredentials_ReturnsFailed()
    {
        await using var db = CreateDb();
        var service = CreateService(db);

        var result = await service.ExchangeCodeAsync("code", "http://localhost/callback");

        Assert.False(result.Success);
        Assert.Contains("credentials not configured", result.Error);
    }

    [Fact]
    public async Task ExchangeCode_SuccessfulResponse_StoresTokens()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            ClientId = "client-id",
            ClientSecret = "client-secret",
        });
        await db.SaveChangesAsync();

        var tokenResponse = new
        {
            access_token = "new-access-token",
            token_type = "Bearer",
            scope = "user-library-read",
            expires_in = 3600,
            refresh_token = "new-refresh-token",
        };

        var handler = new FakeHttpHandler(HttpStatusCode.OK, JsonSerializer.Serialize(tokenResponse));
        var service = CreateService(db, handler);

        var result = await service.ExchangeCodeAsync("auth-code", "http://localhost/callback");

        Assert.True(result.Success);

        var settings = await db.SpotifySettings.FirstAsync();
        Assert.Equal("new-access-token", settings.AccessToken);
        Assert.Equal("new-refresh-token", settings.RefreshToken);
        Assert.NotNull(settings.TokenExpiresAtUtc);
        Assert.NotNull(settings.ConnectedAtUtc);
    }

    [Fact]
    public async Task ExchangeCode_FailedResponse_ReturnsError()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            ClientId = "client-id",
            ClientSecret = "client-secret",
        });
        await db.SaveChangesAsync();

        var handler = new FakeHttpHandler(HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\"}");
        var service = CreateService(db, handler);

        var result = await service.ExchangeCodeAsync("bad-code", "http://localhost/callback");

        Assert.False(result.Success);
        Assert.Equal("invalid_grant", result.Error);
    }

    [Fact]
    public async Task ExchangeCode_FailedResponse_SurfacesErrorDescription()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            ClientId = "client-id",
            ClientSecret = "client-secret",
        });
        await db.SaveChangesAsync();

        var handler = new FakeHttpHandler(
            HttpStatusCode.BadRequest,
            "{\"error\":\"invalid_client\",\"error_description\":\"Invalid client secret\"}");
        var service = CreateService(db, handler);

        var result = await service.ExchangeCodeAsync("auth-code", "http://localhost/callback");

        Assert.False(result.Success);
        Assert.Equal("invalid_client: Invalid client secret", result.Error);
    }

    [Fact]
    public async Task ExchangeCode_FailedResponseNonJsonBody_ReturnsStatusFallback()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            ClientId = "client-id",
            ClientSecret = "client-secret",
        });
        await db.SaveChangesAsync();

        var handler = new FakeHttpHandler(HttpStatusCode.ServiceUnavailable, "upstream down");
        var service = CreateService(db, handler);

        var result = await service.ExchangeCodeAsync("auth-code", "http://localhost/callback");

        Assert.False(result.Success);
        Assert.Contains("ServiceUnavailable", result.Error);
    }

    [Fact]
    public async Task RefreshAccessToken_WithoutRefreshToken_ReturnsFailed()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            ClientId = "client-id",
            ClientSecret = "client-secret",
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);

        var result = await service.RefreshAccessTokenAsync();

        Assert.False(result.Success);
        Assert.Contains("No refresh token", result.Error);
    }

    [Fact]
    public async Task RefreshAccessToken_SuccessfulResponse_UpdatesToken()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            ClientId = "client-id",
            ClientSecret = "client-secret",
            AccessToken = "old-access",
            RefreshToken = "existing-refresh",
            TokenExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5),
            ConnectedAtUtc = DateTime.UtcNow.AddHours(-1),
        });
        await db.SaveChangesAsync();

        var tokenResponse = new
        {
            access_token = "refreshed-access-token",
            token_type = "Bearer",
            scope = "user-library-read",
            expires_in = 3600,
        };

        var handler = new FakeHttpHandler(HttpStatusCode.OK, JsonSerializer.Serialize(tokenResponse));
        var service = CreateService(db, handler);

        var result = await service.RefreshAccessTokenAsync();

        Assert.True(result.Success);

        var settings = await db.SpotifySettings.FirstAsync();
        Assert.Equal("refreshed-access-token", settings.AccessToken);
        Assert.Equal("existing-refresh", settings.RefreshToken);
        Assert.True(settings.TokenExpiresAtUtc > DateTime.UtcNow);
    }

    [Fact]
    public async Task RefreshAccessToken_WithNewRefreshToken_UpdatesBothTokens()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            ClientId = "client-id",
            ClientSecret = "client-secret",
            AccessToken = "old-access",
            RefreshToken = "old-refresh",
            TokenExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5),
            ConnectedAtUtc = DateTime.UtcNow.AddHours(-1),
        });
        await db.SaveChangesAsync();

        var tokenResponse = new
        {
            access_token = "refreshed-access",
            token_type = "Bearer",
            scope = "user-library-read",
            expires_in = 3600,
            refresh_token = "rotated-refresh",
        };

        var handler = new FakeHttpHandler(HttpStatusCode.OK, JsonSerializer.Serialize(tokenResponse));
        var service = CreateService(db, handler);

        var result = await service.RefreshAccessTokenAsync();

        Assert.True(result.Success);

        var settings = await db.SpotifySettings.FirstAsync();
        Assert.Equal("refreshed-access", settings.AccessToken);
        Assert.Equal("rotated-refresh", settings.RefreshToken);
    }

    [Fact]
    public async Task RefreshAccessToken_WithoutCredentials_ReturnsFailed()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            RefreshToken = "existing-refresh",
        });
        await db.SaveChangesAsync();

        var callCount = 0;
        var handler = new FakeHttpHandler(HttpStatusCode.OK, "{}", () => callCount++);
        var service = CreateService(db, handler);

        var result = await service.RefreshAccessTokenAsync();

        Assert.False(result.Success);
        Assert.Equal("Spotify credentials not configured.", result.Error);
        Assert.Equal(0, callCount);
    }

    [Fact]
    public async Task RefreshAccessToken_WithoutRefreshTokenOrCredentials_ReturnsNoRefreshTokenError()
    {
        await using var db = CreateDb();
        var service = CreateService(db);

        var result = await service.RefreshAccessTokenAsync();

        Assert.False(result.Success);
        Assert.Equal("No refresh token available.", result.Error);
    }

    [Fact]
    public async Task RefreshAccessToken_FailedResponse_ReturnsStatusCodeError()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            ClientId = "client-id",
            ClientSecret = "client-secret",
            RefreshToken = "existing-refresh",
        });
        await db.SaveChangesAsync();

        var handler = new FakeHttpHandler(
            HttpStatusCode.BadRequest,
            "{\"error\":\"invalid_request\",\"error_description\":\"Missing parameter\"}");
        var service = CreateService(db, handler);

        var result = await service.RefreshAccessTokenAsync();

        Assert.False(result.Success);
        Assert.Equal("Token refresh failed: BadRequest", result.Error);
    }

    [Fact]
    public async Task RefreshAccessToken_NullJsonPayload_ReturnsParseError()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            ClientId = "client-id",
            ClientSecret = "client-secret",
            RefreshToken = "existing-refresh",
        });
        await db.SaveChangesAsync();

        var handler = new FakeHttpHandler(HttpStatusCode.OK, "null");
        var service = CreateService(db, handler);

        var result = await service.RefreshAccessTokenAsync();

        Assert.False(result.Success);
        Assert.Equal("Failed to parse refresh token response.", result.Error);
    }

    [Fact]
    public async Task RefreshAccessToken_CallerGivesUp_StillStoresTheRotatedToken()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(ConnectedSettings());
        await db.SaveChangesAsync();

        var sent = new TaskCompletionSource();
        var answer = new TaskCompletionSource();
        var sentTokens = new List<string>();
        var handler = new DelegateHttpHandler(async (request, ct) =>
        {
            sentTokens.Add(await request.Content!.ReadAsStringAsync(ct));
            sent.TrySetResult();
            await answer.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"access_token\":\"a\",\"token_type\":\"Bearer\",\"expires_in\":3600,\"refresh_token\":\"rotated\"}"),
            };
        });
        var service = CreateService(db, handler);

        using var cts = new CancellationTokenSource();
        var refresh = service.RefreshAccessTokenAsync(cts.Token);
        await sent.Task;
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
        answer.SetResult();

        // The next refresh waits for the abandoned one, then sends the token that one stored.
        await service.RefreshAccessTokenAsync();
        Assert.Contains("refresh_token=rotated", sentTokens[1]);
    }

    [Fact]
    public async Task EnsureValidToken_ConcurrentCallers_RefreshOnce()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(ConnectedSettings());
        await db.SaveChangesAsync();

        var calls = 0;
        var sent = new TaskCompletionSource();
        var answer = new TaskCompletionSource();
        var service = CreateService(db, new DelegateHttpHandler(async (_, _) =>
        {
            calls++;
            sent.TrySetResult();
            await answer.Task;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"access_token\":\"a\",\"token_type\":\"Bearer\",\"expires_in\":3600}"),
            };
        }));

        var first = service.EnsureValidTokenAsync();
        await sent.Task;
        var second = service.EnsureValidTokenAsync();
        answer.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task EnsureValidToken_NotConnected_DoesNotRefresh()
    {
        await using var db = CreateDb();
        var callCount = 0;
        var handler = new FakeHttpHandler(HttpStatusCode.OK, "{}", () => callCount++);
        var service = CreateService(db, handler);

        await service.EnsureValidTokenAsync();

        Assert.Equal(0, callCount);
    }

    [Fact]
    public async Task EnsureValidToken_TokenNotExpiringSoon_DoesNotRefresh()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            ClientId = "client-id",
            ClientSecret = "client-secret",
            AccessToken = "access",
            RefreshToken = "refresh",
            TokenExpiresAtUtc = DateTime.UtcNow.AddHours(1),
            ConnectedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var callCount = 0;
        var handler = new FakeHttpHandler(HttpStatusCode.OK, "{}", () => callCount++);
        var service = CreateService(db, handler);

        await service.EnsureValidTokenAsync();

        Assert.Equal(0, callCount);
    }

    [Fact]
    public async Task RefreshAccessToken_InvalidGrant_DropsTheTokensAndIsNotRetried()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(ConnectedSettings());
        await db.SaveChangesAsync();

        var callCount = 0;
        var handler = new FakeHttpHandler(HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\"}", () => callCount++);
        var service = CreateService(db, handler);

        await service.EnsureValidTokenAsync();
        await service.EnsureValidTokenAsync();
        await service.RefreshAccessTokenAsync();

        Assert.Equal(1, callCount);
        var settings = await db.SpotifySettings.FirstAsync();
        Assert.False(settings.IsConnected);
        Assert.Null(settings.AccessToken);
        Assert.Null(settings.RefreshToken);
    }

    [Fact]
    public async Task RefreshAccessToken_InvalidGrant_KeepsSyncedData()
    {
        await using var db = CreateDb();
        var settings = ConnectedSettings();
        settings.SpotifyLikedMatchTotal = 12;
        db.SpotifySettings.Add(settings);
        db.SpotifyTrackLibraryMatches.Add(new SpotifyTrackLibraryMatch
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            SpotifyTrackId = "track-1",
        });
        db.WishlistSources.Add(new WishlistSource
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            SourceType = WishlistSourceType.LikedSongs,
            Name = "Liked Songs",
            AutoSync = true,
        });
        await db.SaveChangesAsync();

        var service = CreateService(db, new FakeHttpHandler(HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\"}"));
        await service.RefreshAccessTokenAsync();

        Assert.False((await db.SpotifySettings.FirstAsync()).IsConnected);
        Assert.Equal(12, (await db.SpotifySettings.FirstAsync()).SpotifyLikedMatchTotal);
        Assert.Equal(1, await db.SpotifyTrackLibraryMatches.IgnoreQueryFilters().CountAsync());
        Assert.True((await db.WishlistSources.IgnoreQueryFilters().SingleAsync()).AutoSync);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "{\"error\":\"invalid_client\"}")]
    [InlineData(HttpStatusCode.Unauthorized, "{\"error\":\"invalid_client\"}")]
    [InlineData(HttpStatusCode.BadRequest, "{\"error\":\"invalid_request\",\"error_description\":\"invalid_grant\"}")]
    [InlineData(HttpStatusCode.BadRequest, "[\"invalid_grant\"]")]
    [InlineData(HttpStatusCode.BadRequest, "{\"error\":{\"status\":400}}")]
    [InlineData(HttpStatusCode.BadRequest, "invalid_grant")]
    [InlineData(HttpStatusCode.TooManyRequests, "{\"error\":\"invalid_grant\"}")]
    [InlineData(HttpStatusCode.InternalServerError, "{\"error\":\"server_error\"}")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "upstream down")]
    public async Task RefreshAccessToken_OtherFailures_KeepTheConnection(HttpStatusCode statusCode, string body)
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(ConnectedSettings());
        await db.SaveChangesAsync();

        var service = CreateService(db, new FakeHttpHandler(statusCode, body));
        var result = await service.RefreshAccessTokenAsync();

        Assert.False(result.Success);
        Assert.Equal($"Token refresh failed: {statusCode}", result.Error);
        var settings = await db.SpotifySettings.FirstAsync();
        Assert.Equal("old-access", settings.AccessToken);
        Assert.Equal("old-refresh", settings.RefreshToken);
        Assert.False((await service.GetStatusAsync()).ReconnectNeeded);
    }

    [Fact]
    public async Task RefreshAccessToken_NetworkFailure_KeepsTheConnection()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(ConnectedSettings());
        await db.SaveChangesAsync();

        var service = CreateService(db, new DelegateHttpHandler((_, _) => throw new HttpRequestException("no route")));
        await service.RefreshAccessTokenAsync();

        Assert.True((await db.SpotifySettings.FirstAsync()).IsConnected);
        Assert.False((await service.GetStatusAsync()).ReconnectNeeded);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\"}")]
    [InlineData(HttpStatusCode.OK, "{\"access_token\":\"late-access\",\"token_type\":\"Bearer\",\"expires_in\":3600,\"refresh_token\":\"late-refresh\"}")]
    public async Task RefreshAccessToken_AnswerForATokenReplacedMeanwhile_LeavesTheNewLoginAlone(HttpStatusCode statusCode, string body)
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(ConnectedSettings());
        await db.SaveChangesAsync();

        // The user reconnects while Spotify is still answering for the login that is being replaced.
        var handler = new DelegateHttpHandler(async (_, ct) =>
        {
            (await db.SpotifySettings.FirstAsync(ct)).StoreTokens("new-access", "new-refresh", 3600);
            await db.SaveChangesAsync(ct);
            return new HttpResponseMessage(statusCode) { Content = new StringContent(body) };
        });
        var service = CreateService(db, handler);
        await service.RefreshAccessTokenAsync();

        var settings = await db.SpotifySettings.FirstAsync();
        Assert.Equal("new-access", settings.AccessToken);
        Assert.Equal("new-refresh", settings.RefreshToken);
        Assert.False((await service.GetStatusAsync()).ReconnectNeeded);
    }

    [Fact]
    public async Task RefreshAccessToken_ConcurrentCalls_NeverSendAnAlreadyRotatedToken()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(ConnectedSettings());
        await db.SaveChangesAsync();

        var firstSent = new TaskCompletionSource();
        var answerFirst = new TaskCompletionSource();
        var sent = new List<string>();
        var handler = new DelegateHttpHandler(async (request, ct) =>
        {
            var form = await request.Content!.ReadAsStringAsync(ct);
            sent.Add(form);
            if (sent.Count == 1)
            {
                firstSent.SetResult();
                await answerFirst.Task;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $"{{\"access_token\":\"a{sent.Count}\",\"token_type\":\"Bearer\",\"expires_in\":3600,\"refresh_token\":\"rotated-{sent.Count}\"}}"),
            };
        });
        var service = CreateService(db, handler);

        var first = service.RefreshAccessTokenAsync();
        await firstSent.Task;
        var second = service.RefreshAccessTokenAsync();
        answerFirst.SetResult();
        await Task.WhenAll(first, second);

        Assert.Contains("refresh_token=old-refresh", sent[0]);
        Assert.Contains("refresh_token=rotated-1", sent[1]);
    }

    [Fact]
    public async Task GetStatus_AfterInvalidGrant_NeedsReconnectUntilTheUserAuthorizesAgain()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(ConnectedSettings());
        await db.SaveChangesAsync();

        await CreateService(db, new FakeHttpHandler(HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\"}"))
            .RefreshAccessTokenAsync();

        var refusedCode = CreateService(db, new FakeHttpHandler(HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\"}"));
        await refusedCode.ExchangeCodeAsync("bad-code", "http://localhost/callback");
        var ended = await refusedCode.GetStatusAsync();
        Assert.False(ended.Connected);
        Assert.True(ended.ReconnectNeeded);

        var granted = CreateService(db, new FakeHttpHandler(
            HttpStatusCode.OK,
            "{\"access_token\":\"a\",\"token_type\":\"Bearer\",\"expires_in\":3600,\"refresh_token\":\"r\"}"));
        var before = DateTime.UtcNow;
        await granted.ExchangeCodeAsync("good-code", "http://localhost/callback");

        var status = await granted.GetStatusAsync();
        Assert.True(status.Connected);
        Assert.False(status.ReconnectNeeded);
        Assert.False(status.LoginExpiresSoon);
        Assert.True(status.ConnectedAt >= before);
        Assert.Equal(status.ConnectedAt + SpotifySettings.LoginLifetime, status.LoginExpiresAt);
    }

    [Fact]
    public async Task ExchangeCode_RefusedCodeWhileConnected_KeepsTheConnection()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(ConnectedSettings());
        await db.SaveChangesAsync();

        var service = CreateService(db, new FakeHttpHandler(HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\"}"));
        await service.ExchangeCodeAsync("bad-code", "http://localhost/callback");

        var status = await service.GetStatusAsync();
        Assert.True(status.Connected);
        Assert.False(status.ReconnectNeeded);
    }

    [Fact]
    public async Task GetStatus_ConnectionFromBeforeAuthorizationTimesWereRecorded_ClaimsNoExpiry()
    {
        await using var db = CreateDb();
        var settings = ConnectedSettings();
        settings.ConnectedAtUtc = DateTime.UtcNow.AddYears(-2);
        settings.TokenExpiresAtUtc = DateTime.UtcNow.AddHours(1);
        db.SpotifySettings.Add(settings);
        await db.SaveChangesAsync();

        var status = await CreateService(db).GetStatusAsync();

        Assert.True(status.Connected);
        Assert.Null(status.LoginExpiresAt);
        Assert.False(status.LoginExpiresSoon);
        Assert.False(status.ReconnectNeeded);
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(170, true)]
    [InlineData(200, true)] // Past the date but still working: a warning, never a dropped login.
    public async Task GetStatus_KnownAuthorizationTime_WarnsShortlyBeforeTheEnd(int daysAgo, bool warns)
    {
        await using var db = CreateDb();
        var settings = ConnectedSettings();
        settings.AuthorizedAtUtc = DateTime.UtcNow.AddDays(-daysAgo);
        db.SpotifySettings.Add(settings);
        await db.SaveChangesAsync();

        var status = await CreateService(db).GetStatusAsync();

        Assert.True(status.Connected);
        Assert.Equal(warns, status.LoginExpiresSoon);
        Assert.False(status.ReconnectNeeded);
    }

    [Fact]
    public async Task Disconnect_AfterInvalidGrant_NoLongerNeedsReconnect()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(ConnectedSettings());
        await db.SaveChangesAsync();
        var service = CreateService(db, new FakeHttpHandler(HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\"}"));
        await service.RefreshAccessTokenAsync();

        await service.DisconnectAsync();

        Assert.False((await service.GetStatusAsync()).ReconnectNeeded);
    }

    private static SpotifySettings ConnectedSettings() => new()
    {
        OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
        ClientId = "client-id",
        ClientSecret = "client-secret",
        AccessToken = "old-access",
        RefreshToken = "old-refresh",
        TokenExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5),
        ConnectedAtUtc = DateTime.UtcNow.AddMonths(-6),
    };

    private static MusicHoarderDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new MusicHoarderDbContext(options);
    }

    private static SpotifyOAuthService CreateService(
        MusicHoarderDbContext db,
        HttpMessageHandler? handler = null,
        IOptions<SpotifyOptions>? spotifyOptions = null)
    {
        var scopeFactory = new SpotifyScopeFactory(db);
        var httpClient = new HttpClient(handler ?? new FakeHttpHandler(HttpStatusCode.OK, "{}"));
        var logger = NullLogger<SpotifyOAuthService>.Instance;
        spotifyOptions ??= Microsoft.Extensions.Options.Options.Create(new SpotifyOptions());
        return new SpotifyOAuthService(scopeFactory, httpClient, new TestOwnerLookupService(), spotifyOptions, logger);
    }

    private sealed class FakeHttpHandler(
        HttpStatusCode statusCode,
        string responseBody,
        Action? onSend = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onSend?.Invoke();
            return Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(responseBody, System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class DelegateHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> sendAsync) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => sendAsync(request, cancellationToken);
    }

    private sealed class SpotifyScopeFactory(MusicHoarderDbContext db) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new SimpleScope(new SimpleServiceProvider(db));
    }

    private sealed class SimpleScope(IServiceProvider provider) : IServiceScope
    {
        public IServiceProvider ServiceProvider { get; } = provider;
        public void Dispose() { }
    }

    private sealed class SimpleServiceProvider(MusicHoarderDbContext db) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(MusicHoarderDbContext)) return db;
            return null;
        }
    }
}
