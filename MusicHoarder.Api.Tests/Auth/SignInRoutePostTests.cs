using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.Middleware;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Invariants;

namespace MusicHoarder.Api.Tests.Auth;

/// <summary>The sign-in routes accept the app's own JSON and bodyless requests, not forms or cross-site ones.</summary>
public class SignInRoutePostTests
{
    [Theory]
    [InlineData("/api/auth/demo-login", "application/x-www-form-urlencoded", "cross-site")]
    [InlineData("/api/auth/logout", "application/x-www-form-urlencoded", "cross-site")]
    [InlineData("/api/auth/demo-login", "application/x-www-form-urlencoded", null)]
    [InlineData("/api/auth/logout", "application/x-www-form-urlencoded", null)]
    [InlineData("/api/auth/demo-login", "multipart/form-data; boundary=x", null)]
    [InlineData("/api/auth/logout", "multipart/form-data; boundary=x", null)]
    [InlineData("/api/auth/demo-login", "text/plain", null)]
    [InlineData("/api/auth/logout", "text/plain", null)]
    [InlineData("/api/auth/demo-login", null, "cross-site")]
    [InlineData("/api/auth/logout", null, "cross-site")]
    public async Task Form_or_cross_site_post_is_refused_and_sets_no_cookies(string path, string? contentType, string? fetchSite)
    {
        // Plain HTTP hosts may receive form POSTs without Fetch Metadata.
        var response = await PostAsync(path, contentType, "https://foreign.example", fetchSite);

        Assert.Empty(response.Cookies);
        Assert.Equal(StatusCodes.Status403Forbidden, response.Status);
    }

    [Theory]
    [InlineData("same-origin")]
    [InlineData(null)]
    public async Task The_apps_own_bodyless_post_still_signs_in(string? fetchSite)
    {
        var response = await PostAsync("/api/auth/demo-login", null, "http://music.example", fetchSite);
        Assert.Equal(StatusCodes.Status200OK, response.Status);
        Assert.Contains(response.Cookies, c => c.StartsWith("mh_session=") && !c.StartsWith("mh_session=;"));
    }

    private static async Task<(int Status, string[] Cookies)> PostAsync(
        string path, string? contentType, string origin, string? fetchSite)
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Users.Add(new User
            {
                Id = TestUsers.DemoId,
                Email = "demo@example.test",
                EmailNormalized = User.Normalize("demo@example.test"),
                Role = UserRole.Demo,
            });
            await seed.SaveChangesAsync();
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new MusicHoarderDbContext(options));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<IOptionsMonitor<AuthOptions>>(new TestOptionsMonitor<AuthOptions>(new AuthOptions()));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new FrontendOptions { PublicBaseUrl = "http://music.example" }));
        services.AddSingleton<ISessionCookieService, SessionCookieService>();
        services.AddSingleton<IAuthService>(sp => new AuthService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new ConsoleMagicLinkSender(NullLogger<ConsoleMagicLinkSender>.Instance),
            new TestHostEnvironment("Production"),
            sp.GetRequiredService<IOptionsMonitor<AuthOptions>>(),
            NullLogger<AuthService>.Instance));
        services.AddSingleton<IAccountSwitchService, AccountSwitchService>();

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.Request.Method = "POST";
        http.Request.Scheme = "http";
        http.Request.Host = new HostString("music.example", 5050);
        http.Request.Path = path;
        http.Request.Headers.Origin = origin;
        if (fetchSite is not null)
            http.Request.Headers["Sec-Fetch-Site"] = fetchSite;
        http.Request.ContentType = contentType;
        http.Response.Body = new MemoryStream();

        // The endpoint production runs for this path, its filters included.
        var route = RouteTable.Resolve("POST", path)!;
        http.SetEndpoint(route.Endpoint);
        var requireAuth = new RequireAuthMiddleware(route.Endpoint.RequestDelegate!);
        var authenticate = new AuthenticationMiddleware(ctx => requireAuth.InvokeAsync(ctx, new TestCurrentUserAccessor()));
        await authenticate.InvokeAsync(http, provider.GetRequiredService<IAuthService>(), provider.GetRequiredService<ISessionCookieService>());
        return (http.Response.StatusCode, http.Response.Headers.SetCookie.Select(c => c!).ToArray());
    }

    private sealed class TestHostEnvironment(string env) : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = env;
        public string ApplicationName { get; set; } = "MusicHoarder.Api.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private sealed class TestOptionsMonitor<T>(T value) : Microsoft.Extensions.Options.IOptionsMonitor<T> where T : class
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
