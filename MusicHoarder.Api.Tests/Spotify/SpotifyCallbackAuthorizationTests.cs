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

    private static string ValidStateQuery(SpotifyOptions options)
        => $"?code=DUMMY_CODE&state={SpotifyOAuthStateProtector.Create(PublicBaseUrl, SpotifyOAuthStateProtector.SigningKeyFor(options))}";

    private static async Task<(int Status, string Body)> InvokeCallbackAsync(
        CurrentUser user, RecordingOAuth oauth, string query, SpotifyOptions? spotifyOptions = null,
        string publicBaseUrl = PublicBaseUrl)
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
        ctx.Request.Headers["X-Spotify-Callback-Mode"] = "json";
        ctx.SetEndpoint(endpoint);
        ctx.Response.Body = new MemoryStream();

        await endpoint.RequestDelegate!(ctx);

        ctx.Response.Body.Position = 0;
        return (ctx.Response.StatusCode, await new StreamReader(ctx.Response.Body).ReadToEndAsync());
    }

    private sealed class RecordingOAuth : ISpotifyOAuthService
    {
        public List<string> ExchangedCodes { get; } = [];

        public Task<SpotifyTokenResult> ExchangeCodeAsync(string code, string redirectUri, CancellationToken ct = default)
        {
            ExchangedCodes.Add(code);
            return Task.FromResult(new SpotifyTokenResult(true));
        }

        public Task<SpotifyConnectResult> GetAuthorizationUrlAsync(string redirectUri, string? returnOrigin = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyTokenResult> RefreshAccessTokenAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyStatusResult> GetStatusAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task DisconnectAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task SaveCredentialsAsync(string clientId, string clientSecret, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyCredentialsResult> GetCredentialsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task EnsureValidTokenAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }
}
