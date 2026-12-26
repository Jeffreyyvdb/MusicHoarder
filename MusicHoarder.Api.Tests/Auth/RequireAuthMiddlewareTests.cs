using Microsoft.AspNetCore.Http;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.Middleware;

namespace MusicHoarder.Api.Tests.Auth;

public class RequireAuthMiddlewareTests
{
    [Theory]
    [InlineData("/api/people")]
    [InlineData("/api/people/invites")]
    [InlineData("/songs")]
    [InlineData("/api/sync/status")] // cookie-authed owner read, deliberately not allowlisted
    public async Task CookieGatedPaths_Require401_WhenAnonymous(string path)
    {
        var (ctx, nextCalled) = await RunAsync(path, user: null);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, ctx.Response.StatusCode);
    }

    [Theory]
    [InlineData("/api/version")]
    [InlineData("/api/version/")]
    [InlineData("/API/Version/latest")]
    [InlineData("/api/auth/me")]
    [InlineData("/api/share/tok/songs/3/stream")]
    [InlineData("/alive")]
    [InlineData("/health")]
    [InlineData("/openapi/v1.json")]
    [InlineData("/scalar/v1")]
    [InlineData("/scalar")]
    [InlineData("/api/sync/like/")]
    // Machine-to-machine sync has no cookie session; SyncApiKeyFilter is the gate.
    // /like was missing from the allowlist once and 401'd before that filter ran.
    [InlineData("/api/sync/check")]
    [InlineData("/api/sync/upload")]
    [InlineData("/api/sync/like")]
    // Anonymous invite peek and accept; owner-only management stays under /api/people.
    [InlineData("/api/invite/some-token")]
    [InlineData("/api/invite/accept")]
    // OpenSubsonic REST facade handles its own token auth and returns HTTP 200 error 40.
    [InlineData("/rest/ping")]
    [InlineData("/rest/ping.view")]
    public async Task AllowlistedPathsAndTheirChildren_PassThrough_WithoutASession(string path)
    {
        var (_, nextCalled) = await RunAsync(path, user: null);

        Assert.True(nextCalled);
    }

    private static async Task<(HttpContext Context, bool NextCalled)> RunAsync(string path, CurrentUser? user)
    {
        var nextCalled = false;
        var middleware = new RequireAuthMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        var ctx = new DefaultHttpContext();
        ctx.Request.Path = path;
        await middleware.InvokeAsync(ctx, new TestCurrentUserAccessor(user));
        return (ctx, nextCalled);
    }
}
