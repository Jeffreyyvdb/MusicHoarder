using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Spotify;

/// <summary>
/// GET /api/spotify/callback rewrites the owner-global Spotify tokens, so it must be
/// admin-only like /connect, /disconnect and PUT /credentials. A member or the demo account must
/// never reach the code exchange, and neither may a code that arrives without a state /connect
/// issued for this environment: otherwise a crafted link opened by the owner would connect the
/// instance to someone else's Spotify account.
/// </summary>
public class SpotifyCallbackAuthorizationTests
{
    private const string PublicBaseUrl = "https://music.example";

    [Fact]
    public async Task Callback_rejects_member_and_demo_without_exchanging_the_code()
    {
        foreach (var user in new[] { TestCurrentUserAccessor.FriendUser, TestCurrentUserAccessor.DemoUser })
        {
            var oauth = new RecordingOAuth();
            var (status, body) = await InvokeCallbackAsync(user, oauth, ValidStateQuery(new SpotifyOptions()));

            Assert.Equal(StatusCodes.Status403Forbidden, status);
            Assert.Contains("admin_required", body);
            Assert.Empty(oauth.ExchangedCodes);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("configured-signing-key")]
    public async Task Callback_exchanges_the_code_for_an_admin_with_a_state_it_issued(string configuredKey)
    {
        var options = new SpotifyOptions { OAuthStateSigningKey = configuredKey };
        var oauth = new RecordingOAuth();
        var (status, body) = await InvokeCallbackAsync(TestCurrentUserAccessor.OwnerUser, oauth, ValidStateQuery(options), options);

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.Contains("\"connected\":true", body);
        Assert.Equal(["DUMMY_CODE"], oauth.ExchangedCodes);
    }

    public static TheoryData<string, string> UnissuedStates() => new()
    {
        { "", "?code=DUMMY_CODE" },
        { "", "?code=DUMMY_CODE&state=anything" },
        { "", $"?code=DUMMY_CODE&state={SpotifyOAuthStateProtector.Create(PublicBaseUrl, "attacker-key")}" },
        { "", $"?code=DUMMY_CODE&state={SpotifyOAuthStateProtector.Create("https://other.example", SpotifyOAuthStateProtector.SigningKeyFor(new SpotifyOptions()))}" },
        { "configured-signing-key", "?code=DUMMY_CODE" },
        { "configured-signing-key", $"?code=DUMMY_CODE&state={SpotifyOAuthStateProtector.Create(PublicBaseUrl, SpotifyOAuthStateProtector.SigningKeyFor(new SpotifyOptions()))}" },
    };

    [Fact]
    public async Task Callback_without_a_public_base_url_accepts_an_empty_origin_state_under_the_process_key()
    {
        var options = new SpotifyOptions();
        var oauth = new RecordingOAuth();
        var state = SpotifyOAuthStateProtector.Create("", SpotifyOAuthStateProtector.SigningKeyFor(options));
        var (_, body) = await InvokeCallbackAsync(
            TestCurrentUserAccessor.OwnerUser, oauth, $"?code=DUMMY_CODE&state={state}", options, publicBaseUrl: "");

        Assert.Contains("\"connected\":true", body);
        Assert.Equal(["DUMMY_CODE"], oauth.ExchangedCodes);
    }

    // Another deployment sharing the key, also without a base URL, could have minted this state.
    [Fact]
    public async Task Callback_rejects_an_empty_origin_state_under_a_configured_key()
    {
        var options = new SpotifyOptions { OAuthStateSigningKey = "configured-signing-key" };
        var oauth = new RecordingOAuth();
        var state = SpotifyOAuthStateProtector.Create("", "configured-signing-key");
        var (_, body) = await InvokeCallbackAsync(
            TestCurrentUserAccessor.OwnerUser, oauth, $"?code=DUMMY_CODE&state={state}", options, publicBaseUrl: "");

        Assert.Contains("Invalid or expired OAuth state.", body);
        Assert.Empty(oauth.ExchangedCodes);
    }

    // Regression: with no signing key configured the callback used to skip the state check and exchange any code.
    [Theory]
    [MemberData(nameof(UnissuedStates))]
    public async Task Callback_rejects_a_state_it_did_not_issue_without_exchanging_the_code(string configuredKey, string query)
    {
        var oauth = new RecordingOAuth();
        var (status, body) = await InvokeCallbackAsync(
            TestCurrentUserAccessor.OwnerUser, oauth, query, new SpotifyOptions { OAuthStateSigningKey = configuredKey });

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.Contains("Invalid or expired OAuth state.", body);
        Assert.Empty(oauth.ExchangedCodes);
    }

    public static TheoryData<string, string?, string> CallbackErrorBranches() => new()
    {
        { "?error=access_denied&error_description=User%20denied%20access", null, "User denied access" },
        { "?error=access_denied", null, "access_denied" },
        { "", null, "Authorization code missing." },
        { "?code=DUMMY_CODE&state=forged", null, "Invalid or expired OAuth state." },
        { "VALID_STATE", "Token exchange failed.", "Token exchange failed." },
        { "VALID_STATE", "", "Could not complete Spotify connection." },
    };

    [Theory]
    [MemberData(nameof(CallbackErrorBranches))]
    public async Task Callback_errors_return_json_redirect_or_bad_request_depending_on_mode(
        string queryTemplate, string? exchangeError, string expectedMessage)
    {
        var options = new SpotifyOptions();

        // JSON mode -> 200 OK with { connected: false, error }
        var jsonOAuth = new RecordingOAuth(exchangeError is null ? new SpotifyTokenResult(true) : new SpotifyTokenResult(false, exchangeError == "" ? null : exchangeError));
        var jsonQuery = queryTemplate == "VALID_STATE" ? ValidStateQuery(options) : queryTemplate;
        var jsonResponse = await InvokeCallbackWithHeadersAsync(
            TestCurrentUserAccessor.OwnerUser, jsonOAuth, jsonQuery, options, PublicBaseUrl, jsonMode: true);
        Assert.Equal(StatusCodes.Status200OK, jsonResponse.Status);
        var jsonDoc = System.Text.Json.JsonDocument.Parse(jsonResponse.Body).RootElement;
        Assert.False(jsonDoc.GetProperty("connected").GetBoolean());
        Assert.Equal(expectedMessage, jsonDoc.GetProperty("error").GetString());

        // Browser redirect mode -> 302 Found with escaped spotify_error query parameter
        var redirectOAuth = new RecordingOAuth(exchangeError is null ? new SpotifyTokenResult(true) : new SpotifyTokenResult(false, exchangeError == "" ? null : exchangeError));
        var redirectQuery = queryTemplate == "VALID_STATE" ? ValidStateQuery(options) : queryTemplate;
        var redirectResponse = await InvokeCallbackWithHeadersAsync(
            TestCurrentUserAccessor.OwnerUser, redirectOAuth, redirectQuery, options, PublicBaseUrl, jsonMode: false);
        Assert.Equal(StatusCodes.Status302Found, redirectResponse.Status);
        Assert.Equal(
            $"{PublicBaseUrl}/spotify?spotify_error={Uri.EscapeDataString(expectedMessage)}",
            redirectResponse.Location);

        // Direct API mode (no PublicBaseUrl, no JSON mode header) -> 400 BadRequest with { message }
        var badRequestOAuth = new RecordingOAuth(exchangeError is null ? new SpotifyTokenResult(true) : new SpotifyTokenResult(false, exchangeError == "" ? null : exchangeError));
        var badRequestQuery = queryTemplate == "VALID_STATE"
            ? $"?code=DUMMY_CODE&state={SpotifyOAuthStateProtector.Create("", SpotifyOAuthStateProtector.SigningKeyFor(options))}"
            : queryTemplate;
        var badRequestResponse = await InvokeCallbackWithHeadersAsync(
            TestCurrentUserAccessor.OwnerUser, badRequestOAuth, badRequestQuery, options, publicBaseUrl: "", jsonMode: false);
        Assert.Equal(StatusCodes.Status400BadRequest, badRequestResponse.Status);
        var badRequestDoc = System.Text.Json.JsonDocument.Parse(badRequestResponse.Body).RootElement;
        Assert.Equal(expectedMessage, badRequestDoc.GetProperty("message").GetString());
    }

    public static TheoryData<string> SpotifyReadPaths() => new()
    {
        "/api/spotify/liked-songs",
        "/api/spotify/liked-songs/comparison",
        "/api/spotify/liked-songs/comparison/summary",
        "/api/spotify/playlists",
        "/api/spotify/playlists/pl-1/tracks",
    };

    [Theory]
    [MemberData(nameof(SpotifyReadPaths))]
    public async Task Spotify_read_endpoints_map_not_connected_and_rate_limit_exceptions(string path)
    {
        var notConnected = await MusicHoarder.Api.Tests.Endpoints.RouteHarness.SendAsync(
            TestCurrentUserAccessor.OwnerUser,
            "GET",
            path,
            services =>
            {
                services.AddSingleton<ISpotifyApiService>(new ThrowingSpotifyApiService(() => new SpotifyNotConnectedException()));
                services.AddSingleton<ISpotifyLibraryComparisonService>(new ThrowingComparisonService(() => new SpotifyNotConnectedException()));
            });

        Assert.Equal(StatusCodes.Status401Unauthorized, notConnected.Status);
        Assert.Equal("spotify_not_connected", notConnected.Error);

        var rateLimited = await MusicHoarder.Api.Tests.Endpoints.RouteHarness.SendAsync(
            TestCurrentUserAccessor.OwnerUser,
            "GET",
            path,
            services =>
            {
                services.AddSingleton<ISpotifyApiService>(new ThrowingSpotifyApiService(() => new SpotifyRateLimitException("rate limited")));
                services.AddSingleton<ISpotifyLibraryComparisonService>(new ThrowingComparisonService(() => new SpotifyRateLimitException("rate limited")));
            });

        Assert.Equal(StatusCodes.Status429TooManyRequests, rateLimited.Status);
        Assert.Equal("rate_limit_exceeded", rateLimited.Error);
    }

    [Theory]
    [MemberData(nameof(SpotifyReadPaths))]
    public async Task Spotify_read_endpoints_short_circuit_non_owners_with_401_without_calling_services(string path)
    {
        foreach (var user in new[] { TestCurrentUserAccessor.FriendUser, TestCurrentUserAccessor.DemoUser })
        {
            var apiCalled = false;
            var comparisonCalled = false;
            var response = await MusicHoarder.Api.Tests.Endpoints.RouteHarness.SendAsync(
                user,
                "GET",
                path,
                services =>
                {
                    services.AddSingleton<ISpotifyApiService>(new ThrowingSpotifyApiService(() =>
                    {
                        apiCalled = true;
                        return new InvalidOperationException("Should not be called.");
                    }));
                    services.AddSingleton<ISpotifyLibraryComparisonService>(new ThrowingComparisonService(() =>
                    {
                        comparisonCalled = true;
                        return new InvalidOperationException("Should not be called.");
                    }));
                });

            Assert.Equal(StatusCodes.Status401Unauthorized, response.Status);
            Assert.Equal("spotify_not_connected", response.Error);
            Assert.False(apiCalled);
            Assert.False(comparisonCalled);
        }
    }

    [Fact]
    public async Task Liked_songs_comparison_returns_400_for_invalid_match_status()
    {
        var response = await MusicHoarder.Api.Tests.Endpoints.RouteHarness.SendAsync(
            TestCurrentUserAccessor.OwnerUser,
            "GET",
            "/api/spotify/liked-songs/comparison?matchStatus=bogus",
            services =>
            {
                services.AddSingleton<ISpotifyLibraryComparisonService>(new ThrowingComparisonService(() => new SpotifyNotConnectedException()));
            });

        Assert.Equal(StatusCodes.Status400BadRequest, response.Status);
        Assert.Equal("invalid_match_status", response.Error);
    }

    private static string ValidStateQuery(SpotifyOptions options)
        => $"?code=DUMMY_CODE&state={SpotifyOAuthStateProtector.Create(PublicBaseUrl, SpotifyOAuthStateProtector.SigningKeyFor(options))}";

    private static async Task<(int Status, string Body)> InvokeCallbackAsync(
        CurrentUser user, RecordingOAuth oauth, string query, SpotifyOptions? spotifyOptions = null,
        string publicBaseUrl = PublicBaseUrl)
    {
        var result = await InvokeCallbackWithHeadersAsync(user, oauth, query, spotifyOptions, publicBaseUrl, jsonMode: true);
        return (result.Status, result.Body);
    }

    private static async Task<(int Status, string Body, string? Location)> InvokeCallbackWithHeadersAsync(
        CurrentUser user, RecordingOAuth oauth, string query, SpotifyOptions? spotifyOptions = null,
        string publicBaseUrl = PublicBaseUrl, bool jsonMode = true)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton<ISpotifyOAuthService>(oauth);
        // Other routes in the group only need their service types to be known so parameter binding resolves.
        builder.Services.AddSingleton<ISpotifyApiService>(_ => null!);
        builder.Services.AddSingleton<ISpotifyLibraryComparisonService>(_ => null!);
        builder.Services.AddSingleton<ICurrentUserAccessor>(new TestCurrentUserAccessor(user));
        builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new FrontendOptions { PublicBaseUrl = publicBaseUrl }));
        builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(spotifyOptions ?? new SpotifyOptions()));
        await using var app = builder.Build();
        ((IEndpointRouteBuilder)app).MapSpotifyEndpoints();

        var endpoint = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(d => d.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == "/api/spotify/callback");

        var ctx = new DefaultHttpContext { RequestServices = app.Services };
        ctx.Request.Method = HttpMethods.Get;
        ctx.Request.QueryString = new QueryString(query);
        if (jsonMode)
            ctx.Request.Headers["X-Spotify-Callback-Mode"] = "json";
        ctx.SetEndpoint(endpoint);
        ctx.Response.Body = new MemoryStream();

        await endpoint.RequestDelegate!(ctx);

        ctx.Response.Body.Position = 0;
        var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
        var location = ctx.Response.Headers.Location.FirstOrDefault();
        return (ctx.Response.StatusCode, body, location);
    }

    private sealed class RecordingOAuth(SpotifyTokenResult? exchangeResult = null) : ISpotifyOAuthService
    {
        public List<string> ExchangedCodes { get; } = [];

        public Task<SpotifyTokenResult> ExchangeCodeAsync(string code, string redirectUri, CancellationToken ct = default)
        {
            ExchangedCodes.Add(code);
            return Task.FromResult(exchangeResult ?? new SpotifyTokenResult(true));
        }

        public Task<SpotifyConnectResult> GetAuthorizationUrlAsync(string redirectUri, string? returnOrigin = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyTokenResult> RefreshAccessTokenAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyStatusResult> GetStatusAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task DisconnectAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task SaveCredentialsAsync(string clientId, string clientSecret, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyCredentialsResult> GetCredentialsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyTokenResult> EnsureValidTokenAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class ThrowingSpotifyApiService(Func<Exception> exceptionFactory) : ISpotifyApiService
    {
        public Task<SpotifyLikedSongsResponse> GetLikedSongsAsync(int offset = 0, int limit = 50, CancellationToken ct = default) => throw exceptionFactory();
        public Task<SpotifyPlaylistsResponse> GetPlaylistsAsync(CancellationToken ct = default) => throw exceptionFactory();
        public Task<SpotifyPlaylistTracksResponse> GetPlaylistTracksAsync(string playlistId, int offset = 0, int limit = 50, CancellationToken ct = default) => throw exceptionFactory();
        public Task<SpotifyPlaylistLookupResult> GetPlaylistAsync(string playlistId, CancellationToken ct = default) => throw exceptionFactory();
        public Task<ISpotifyLibraryWriter> BindLibraryAsync(CancellationToken ct = default) => throw exceptionFactory();
    }

    private sealed class ThrowingComparisonService(Func<Exception> exceptionFactory) : ISpotifyLibraryComparisonService
    {
        public Task<SpotifyComparisonResponse> CompareAsync(int offset = 0, int limit = 50, ComparisonMatchStatus? matchStatus = null, CancellationToken ct = default) => throw exceptionFactory();
        public Task<SpotifyComparisonSummaryResponse> GetSummaryAsync(CancellationToken ct = default) => throw exceptionFactory();
        public Task<IReadOnlyDictionary<string, SpotifyLibraryMatchInfo>> UpsertMatchesForTracksAsync(IReadOnlyList<SpotifyTrackItem> tracks, string source, TrackIndex? preloadedIndex, CancellationToken ct = default) => throw exceptionFactory();
        public Task<TrackIndex> LoadTrackIndexAsync(CancellationToken ct = default) => throw exceptionFactory();
        public Task<IReadOnlyList<SpotifyTrackItem>> AttachLibraryMatchesAsync(IReadOnlyList<SpotifyTrackItem> tracks, CancellationToken ct = default) => throw exceptionFactory();
        public Task SyncLikedSongsMatchesAsync(CancellationToken ct = default) => throw exceptionFactory();
    }
}
