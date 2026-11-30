using CsCheck;
using Microsoft.AspNetCore.Http;
using MusicHoarder.Api.Auth.Middleware;

namespace MusicHoarder.Api.Tests.Auth;

public class RequireAuthMiddlewarePropertyTests
{
    private static readonly string[] AnonymousRoutes =
    [
        "/api/version", "/api/version/latest", "/api/sync/check", "/api/sync/upload", "/api/sync/like",
        "/health", "/alive", "/scalar",
    ];

    private static readonly string[] AnonymousSurfaces = ["/api/auth/", "/api/share/", "/api/invite/", "/openapi/", "/scalar/"];

    private static readonly Gen<string> Extension =
        Gen.String[Gen.OneOf(Gen.Char['a', 'z'], Gen.Char['0', '9'], Gen.Const('-'), Gen.Const('/'), Gen.Const('_')), 1, 12];

    private static bool AnonymousByDesign(string path)
    {
        var trimmed = path.Length > 1 && path.EndsWith('/') ? path[..^1] : path;
        return AnonymousSurfaces.Any(surface => path.StartsWith(surface, StringComparison.OrdinalIgnoreCase))
            || AnonymousRoutes.Any(route => trimmed.Equals(route, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("Regression", "#801")]
    public void A_path_that_only_extends_an_anonymous_route_needs_a_session()
    {
        Gen.Select(Gen.OneOf(AnonymousRoutes), Extension)
            .Select((route, extension) => route + extension)
            .Where(path => !AnonymousByDesign(path))
            .Sample(path =>
            {
                var (status, nextCalled) = Run(path);
                Assert.False(nextCalled, path);
                Assert.Equal(StatusCodes.Status401Unauthorized, status);
            });
    }

    [Fact]
    [Trait("Regression", "#801")]
    public void An_anonymous_route_in_any_letter_case_and_with_a_trailing_slash_passes()
    {
        Gen.Select(Gen.OneOf(AnonymousRoutes), Gen.Bool, Gen.Int)
            .Sample((route, trailingSlash, seed) =>
            {
                var random = new Random(seed);
                var cased = string.Concat(route.Select(c => random.Next(2) == 0 ? char.ToUpperInvariant(c) : c));
                Assert.True(Run(trailingSlash ? cased + "/" : cased).NextCalled);
            });
    }

    private static (int Status, bool NextCalled) Run(string path)
    {
        var nextCalled = false;
        var middleware = new RequireAuthMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = path;
        middleware.InvokeAsync(ctx, new TestCurrentUserAccessor()).GetAwaiter().GetResult();
        return (ctx.Response.StatusCode, nextCalled);
    }
}
