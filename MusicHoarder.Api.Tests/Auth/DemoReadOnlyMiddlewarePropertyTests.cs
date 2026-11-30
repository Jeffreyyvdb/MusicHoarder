using CsCheck;
using Microsoft.AspNetCore.Http;
using MusicHoarder.Api.Auth.Middleware;

namespace MusicHoarder.Api.Tests.Auth;

public class DemoReadOnlyMiddlewarePropertyTests
{
    private static readonly string[] DemoWritablePaths =
    [
        "/api/auth/demo-login", "/api/auth/logout", "/api/auth/switch", "/api/auth/request-link", "/api/auth/consume",
        "/api/auth/webauthn/authenticate/begin", "/api/auth/webauthn/authenticate/complete", "/api/invite/accept",
    ];

    private static readonly Gen<string> Extension =
        Gen.String[Gen.OneOf(Gen.Char['a', 'z'], Gen.Char['0', '9'], Gen.Const('-'), Gen.Const('/'), Gen.Const('_')), 1, 12];

    private static bool WritableByDesign(string path)
    {
        var trimmed = path.Length > 1 && path.EndsWith('/') ? path[..^1] : path;
        return DemoWritablePaths.Any(allowed => trimmed.Equals(allowed, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("Regression", "#801")]
    public void The_demo_account_cannot_post_to_a_path_that_only_extends_an_allowed_one()
    {
        Gen.Select(Gen.OneOf(DemoWritablePaths), Extension)
            .Select((allowed, extension) => allowed + extension)
            .Where(path => !WritableByDesign(path))
            .Sample(path =>
            {
                var (status, nextCalled) = Run("POST", path);
                Assert.False(nextCalled, path);
                Assert.Equal(StatusCodes.Status403Forbidden, status);
            });
    }

    [Fact]
    [Trait("Regression", "#801")]
    public void The_demo_account_writes_to_an_allowed_path_by_post_only()
    {
        Gen.Select(Gen.OneOf(DemoWritablePaths), Gen.OneOf("PUT", "PATCH", "DELETE"))
            .Sample((path, method) =>
            {
                Assert.True(Run("POST", path).NextCalled, path);
                Assert.Equal(StatusCodes.Status403Forbidden, Run(method, path).Status);
            });
    }

    private static (int Status, bool NextCalled) Run(string method, string path)
    {
        var nextCalled = false;
        var middleware = new DemoReadOnlyMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        ctx.Response.Body = new MemoryStream();
        middleware.InvokeAsync(ctx, new TestCurrentUserAccessor(TestCurrentUserAccessor.DemoUser)).GetAwaiter().GetResult();
        return (ctx.Response.StatusCode, nextCalled);
    }
}
