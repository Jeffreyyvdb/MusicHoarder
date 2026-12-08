using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>
/// Verifies that the legacy <c>/api/friends/*</c> compatibility layer redirects each pre-#930 route
/// with HTTP 307 (preserving method and body) to its canonical <c>/api/people/*</c> counterpart,
/// while canonical <c>/api/people/*</c> endpoints continue to serve requests directly.
/// </summary>
public class FriendsLegacyRedirectTests
{
    private const string SampleUserId = "0a1b2c3d-4e5f-4a6b-8c9d-e0f1a2b3c4d5";
    private const string SampleInviteId = "1a2b3c4d-5e6f-4a7b-8c9d-e0f1a2b3c4d6";

    [Theory]
    [InlineData("GET", "/api/friends", "/api/people")]
    [InlineData("DELETE", $"/api/friends/{SampleUserId}", $"/api/people/{SampleUserId}")]
    [InlineData("PATCH", $"/api/friends/{SampleUserId}/capabilities", $"/api/people/{SampleUserId}/capabilities")]
    [InlineData("POST", "/api/friends/invites", "/api/people/invites")]
    [InlineData("GET", "/api/friends/invites", "/api/people/invites")]
    [InlineData("DELETE", $"/api/friends/invites/{SampleInviteId}", $"/api/people/invites/{SampleInviteId}")]
    [InlineData("POST", $"/api/friends/{SampleUserId}/grants", $"/api/people/{SampleUserId}/grants")]
    [InlineData("DELETE", $"/api/friends/{SampleUserId}/grants/42", $"/api/people/{SampleUserId}/grants/42")]
    public async Task Legacy_friends_route_returns_307_redirect_to_canonical_people_route(
        string method, string legacyPath, string expectedLocation)
    {
        await using var fixture = await Fixture.StartAsync(TestCurrentUserAccessor.OwnerUser);
        using var request = new HttpRequestMessage(new HttpMethod(method), legacyPath);

        using var response = await fixture.NoRedirectClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
        Assert.Equal(expectedLocation, response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Legacy_friends_redirect_preserves_query_string()
    {
        await using var fixture = await Fixture.StartAsync(TestCurrentUserAccessor.OwnerUser);

        using var response = await fixture.NoRedirectClient.GetAsync("/api/friends?foo=bar&x=1");

        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
        Assert.Equal("/api/people?foo=bar&x=1", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Canonical_people_routes_serve_requests_directly()
    {
        await using var fixture = await Fixture.StartAsync(TestCurrentUserAccessor.OwnerUser);

        using var listResponse = await fixture.NoRedirectClient.GetAsync("/api/people");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        var people = await listResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Array, people.ValueKind);
        Assert.Equal(1, people.GetArrayLength());

        using var createResponse = await fixture.NoRedirectClient.PostAsJsonAsync(
            "/api/people/invites",
            new FriendsEndpoints.CreateInviteRequest("direct@example.com", SendEmail: null));
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);

        using var invitesResponse = await fixture.NoRedirectClient.GetAsync("/api/people/invites");
        Assert.Equal(HttpStatusCode.OK, invitesResponse.StatusCode);
        var invites = await invitesResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, invites.GetArrayLength());
    }

    [Fact]
    public async Task Following_307_from_legacy_friends_routes_reaches_canonical_people_handlers()
    {
        await using var fixture = await Fixture.StartAsync(TestCurrentUserAccessor.OwnerUser);

        using var listResponse = await fixture.FollowingClient.GetAsync("/api/friends");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        var people = await listResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, people.GetArrayLength());

        using var createResponse = await fixture.FollowingClient.PostAsJsonAsync(
            "/api/friends/invites",
            new FriendsEndpoints.CreateInviteRequest("redirected@example.com", SendEmail: null));
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
        var invite = await createResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("redirected@example.com", invite.GetProperty("email").GetString());
    }

    [Fact]
    public async Task Legacy_friends_redirect_still_requires_admin()
    {
        await using var fixture = await Fixture.StartAsync(TestCurrentUserAccessor.FriendUser);

        using var response = await fixture.NoRedirectClient.GetAsync("/api/friends");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly WebApplication _app;

        public HttpClient NoRedirectClient { get; }
        public HttpClient FollowingClient { get; }

        private Fixture(WebApplication app, string baseAddress)
        {
            _app = app;
            NoRedirectClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            {
                BaseAddress = new Uri(baseAddress),
            };
            FollowingClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true, UseCookies = false })
            {
                BaseAddress = new Uri(baseAddress),
            };
        }

        public static async Task<Fixture> StartAsync(CurrentUser caller)
        {
            var dbOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
                .Options;

            await using (var seed = new MusicHoarderDbContext(dbOptions))
            {
                seed.Users.AddRange(
                    new User
                    {
                        Id = TestUsers.OwnerId,
                        Email = "owner@example.com",
                        EmailNormalized = User.Normalize("owner@example.com"),
                        DisplayName = "Owner",
                        Role = UserRole.Admin,
                        CreatedAtUtc = DateTime.UtcNow,
                    },
                    new User
                    {
                        Id = TestUsers.FriendId,
                        Email = "friend@test.local",
                        EmailNormalized = User.Normalize("friend@test.local"),
                        Role = UserRole.Member,
                        CreatedAtUtc = DateTime.UtcNow,
                    });
                await seed.SaveChangesAsync();
            }

            var accessor = new TestCurrentUserAccessor(caller);
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton(dbOptions);
            builder.Services.AddSingleton<ICurrentUserAccessor>(accessor);
            builder.Services.AddScoped(sp => new MusicHoarderDbContext(
                sp.GetRequiredService<DbContextOptions<MusicHoarderDbContext>>(),
                sp.GetRequiredService<ICurrentUserAccessor>()));
            builder.Services.AddSingleton<IMagicLinkSender>(
                new ConsoleMagicLinkSender(NullLogger<ConsoleMagicLinkSender>.Instance));
            builder.Services.AddSingleton<IAuthService>(sp => new AuthService(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<IMagicLinkSender>(),
                new TestHostEnvironment(),
                new TestOptionsMonitor<AuthOptions>(new AuthOptions
                {
                    OwnerEmail = "owner@example.com",
                    DemoUserEmail = "demo@example.com",
                }),
                NullLogger<AuthService>.Instance));
            builder.Services.AddSingleton(
                Microsoft.Extensions.Options.Options.Create(new FrontendOptions { PublicBaseUrl = "https://app.test" }));

            var app = builder.Build();
            ((IEndpointRouteBuilder)app).MapFriendsEndpoints();
            await app.StartAsync();

            return new Fixture(app, app.Urls.First());
        }

        public async ValueTask DisposeAsync()
        {
            NoRedirectClient.Dispose();
            FollowingClient.Dispose();
            await _app.DisposeAsync();
        }
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "MusicHoarder.Api.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class TestOptionsMonitor<T>(T value) : IOptionsMonitor<T> where T : class
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
