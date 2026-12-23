using System.Text.Json;
using Microsoft.AspNetCore.Http;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.Middleware;

namespace MusicHoarder.Api.Tests.Auth;

/// <summary>
/// The demo account is strictly read-only: <see cref="DemoReadOnlyMiddleware"/> denies every unsafe
/// HTTP method for a demo session (deny-by-default), allowing only safe reads and the two auth POSTs
/// the demo needs. Owners and anonymous requests pass through untouched.
/// </summary>
public class DemoReadOnlyMiddlewareTests
{
    [Theory]
    [InlineData("POST", "/songs/1/reset-enrichment")]
    [InlineData("PATCH", "/songs/1/manual-review")]
    [InlineData("DELETE", "/songs/1")]
    [InlineData("POST", "/enrichment/scan")]
    [InlineData("POST", "/api/quality/grade-all")]
    [InlineData("PUT", "/api/settings")]
    [InlineData("PATCH", "/api/auth/me")] // rename-self is owner-only
    [InlineData("PUT", "/api/auth/password")] // demo cannot set or change a password
    [InlineData("DELETE", "/api/auth/password")] // demo cannot remove a password
    [InlineData("DELETE", "/api/auth/logout")] // the allowance is for POST only
    [InlineData("PUT", "/api/share/tok/visit")]
    public async Task demo_unsafe_request_is_rejected_with_403(string method, string path)
    {
        var (ctx, nextCalled) = await InvokeAsync(Demo(), method, path);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
        Assert.Equal("demo_read_only", await ReadErrorAsync(ctx));
    }

    [Theory]
    [InlineData("GET", "/songs")]
    [InlineData("GET", "/songs/1/stream")]
    [InlineData("GET", "/songs/1/cover")]
    [InlineData("HEAD", "/songs")]
    [InlineData("GET", "/api/enrichment/progress")]
    public async Task demo_safe_request_passes_through(string method, string path)
    {
        var (ctx, nextCalled) = await InvokeAsync(Demo(), method, path);

        Assert.True(nextCalled());
        Assert.Equal(StatusCodes.Status200OK, ctx.Response.StatusCode);
    }

    [Theory]
    [InlineData("/api/auth/logout")]
    [InlineData("/api/auth/demo-login")]
    [InlineData("/api/auth/switch")] // back to an account parked in the demo tab's own browser
    [InlineData("/api/auth/request-link")] // /login keeps its form for a demo tab
    [InlineData("/api/auth/consume")] // the emailed link's callback forwards the demo cookie
    [InlineData("/api/auth/setup")]
    [InlineData("/api/auth/login-password")]
    [InlineData("/api/auth/webauthn/authenticate/begin")]
    [InlineData("/api/auth/webauthn/authenticate/complete")]
    [InlineData("/api/invite/accept")]
    public async Task demo_may_post_to_allowlisted_auth_endpoints(string path)
    {
        var (_, nextCalled) = await InvokeAsync(Demo(), "POST", path);

        Assert.True(nextCalled());
    }

    [Theory]
    [InlineData("/api/auth/logout-extra")]
    [InlineData("/api/auth/logout/everywhere")]
    [InlineData("/api/auth/demo-loginX")]
    [InlineData("/api/auth/switch-owner")]
    [InlineData("/api/auth/consume/batch")]
    [InlineData("/api/auth/setup/extra")]
    [InlineData("/api/auth/login-password-extra")]
    [InlineData("/api/auth/webauthn/authenticate")]
    [InlineData("/api/auth/webauthn/authenticate-as")]
    [InlineData("/api/auth/webauthn/authenticate/begin/extra")]
    [InlineData("/api/invite/accept-all")]
    public async Task demo_auth_allowance_does_not_reach_a_path_that_only_starts_like_one(string path)
    {
        var (ctx, nextCalled) = await InvokeAsync(Demo(), "POST", path);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    [Theory]
    [InlineData("/api/auth/logout/")]
    [InlineData("/API/Auth/Logout")]
    public async Task demo_auth_allowance_ignores_case_and_a_trailing_slash(string path)
    {
        var (_, nextCalled) = await InvokeAsync(Demo(), "POST", path);

        Assert.True(nextCalled());
    }

    [Theory]
    [InlineData("/api/share/AbC-123_x/visit")]
    [InlineData("/api/share/AbC-123_x/songs/42/play")]
    public async Task demo_may_send_a_share_links_open_and_play_beacons(string path)
    {
        // A visitor who tried the demo carries its cookie into a share link on the same instance.
        var (_, nextCalled) = await InvokeAsync(Demo(), "POST", path);

        Assert.True(nextCalled());
    }

    [Theory]
    [InlineData("POST", "/api/shares")]
    [InlineData("DELETE", "/api/shares/1")]
    [InlineData("POST", "/api/share/tok/songs/abc/play")]
    [InlineData("POST", "/api/share/tok/extra/visit")]
    public async Task demo_beacon_allowance_is_anchored(string method, string path)
    {
        var (ctx, nextCalled) = await InvokeAsync(Demo(), method, path);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    [Theory]
    [InlineData("/api/auth/webauthn/register/begin")]
    [InlineData("/api/auth/webauthn/register/complete")]
    public async Task demo_may_not_post_to_owner_only_passkey_enrollment(string path)
    {
        var (ctx, nextCalled) = await InvokeAsync(Demo(), "POST", path);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
        Assert.Equal("demo_read_only", await ReadErrorAsync(ctx));
    }

    [Theory]
    [InlineData("/api/auth/logout", "?all=true")]
    [InlineData("/api/auth/logout", "?all=True")]
    [InlineData("/api/auth/logout", "?ALL=TRUE")]
    [InlineData("/api/auth/logout/", "?all=true")]
    [InlineData("/API/Auth/Logout", "?all=true")]
    [InlineData("/api/auth/logout", "?all=false&all=true")]
    [InlineData("/api/auth/logout", "?all=true&all=false")]
    public async Task demo_logout_all_is_rejected_with_403(string path, string queryString)
    {
        var (ctx, nextCalled) = await InvokeAsync(Demo(), "POST", path, queryString);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
        Assert.Equal("demo_read_only", await ReadErrorAsync(ctx));
    }

    [Theory]
    [InlineData("/api/auth/logout", "")]
    [InlineData("/api/auth/logout", "?all=false")]
    [InlineData("/api/auth/logout", "?all=False")]
    [InlineData("/api/auth/logout", "?all=")]
    public async Task demo_single_logout_passes_through(string path, string queryString)
    {
        var (_, nextCalled) = await InvokeAsync(Demo(), "POST", path, queryString);

        Assert.True(nextCalled());
    }

    [Fact]
    public async Task owner_unsafe_request_passes_through()
    {
        var owner = new CurrentUser(WellKnownUsers.OwnerId, "owner@example.com", UserRole.Admin, "Owner");

        var (_, nextCalled) = await InvokeAsync(owner, "DELETE", "/songs/1");

        Assert.True(nextCalled());
    }

    [Fact]
    public async Task owner_logout_all_passes_through()
    {
        var owner = new CurrentUser(WellKnownUsers.OwnerId, "owner@example.com", UserRole.Admin, "Owner");

        var (_, nextCalled) = await InvokeAsync(owner, "POST", "/api/auth/logout", "?all=true");

        Assert.True(nextCalled());
    }

    [Fact]
    public async Task anonymous_unsafe_request_passes_through()
    {
        // RequireAuthMiddleware (upstream) already rejects anonymous traffic; this middleware leaves it alone.
        var (_, nextCalled) = await InvokeAsync(null, "POST", "/songs/1/reset-enrichment");

        Assert.True(nextCalled());
    }

    private static CurrentUser Demo() =>
        new(WellKnownUsers.DemoId, "demo@example.com", UserRole.Demo, "Demo");

    private static async Task<(HttpContext Context, Func<bool> NextCalled)> InvokeAsync(
        CurrentUser? user, string method, string path, string queryString = "")
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        if (!string.IsNullOrEmpty(queryString))
            ctx.Request.QueryString = new QueryString(queryString);
        ctx.Response.Body = new MemoryStream();

        var called = false;
        var middleware = new DemoReadOnlyMiddleware(_ =>
        {
            called = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(ctx, new StubCurrentUserAccessor(user));
        return (ctx, () => called);
    }

    private static async Task<string?> ReadErrorAsync(HttpContext ctx)
    {
        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        return doc.RootElement.GetProperty("error").GetString();
    }

    private sealed class StubCurrentUserAccessor(CurrentUser? user) : ICurrentUserAccessor
    {
        public CurrentUser? User { get; } = user;
        public Guid UserId => User?.Id ?? Guid.Empty;
    }
}
