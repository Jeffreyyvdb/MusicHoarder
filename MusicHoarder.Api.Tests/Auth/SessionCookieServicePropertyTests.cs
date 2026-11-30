using CsCheck;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Auth;

public class SessionCookieServicePropertyTests
{
    private static readonly Action<ISessionCookieService, HttpContext>[] Writes =
    [
        (service, ctx) => service.Write(ctx, Guid.NewGuid()),
        (service, ctx) => service.WriteAlts(ctx, [Guid.NewGuid()]),
        (service, ctx) => service.Clear(ctx),
        (service, ctx) => service.ClearAlts(ctx),
    ];

    [Fact]
    [Trait("Regression", "7f554988")]
    public void Every_session_cookie_is_secure_when_the_browser_reaches_an_https_origin()
    {
        var scheme = Gen.OneOf("https://", "HTTPS://", "Https://", "http://", "HTTP://");
        Gen.Select(scheme, Gen.OneOf("", " "), Gen.Bool, Gen.Int[0, Writes.Length - 1])
            .Sample((publicScheme, padding, requestIsHttps, write) =>
            {
                var services = new ServiceCollection();
                services.AddDataProtection();
                services.Configure<AuthOptions>(_ => { });
                services.Configure<FrontendOptions>(o => o.PublicBaseUrl = padding + publicScheme + "music.example.com");
                services.AddSingleton<ISessionCookieService, SessionCookieService>();
                var service = services.BuildServiceProvider().GetRequiredService<ISessionCookieService>();
                var ctx = new DefaultHttpContext { Request = { Scheme = requestIsHttps ? "https" : "http" } };

                Writes[write](service, ctx);

                var browserOnHttps = requestIsHttps || publicScheme.Equals("https://", StringComparison.OrdinalIgnoreCase);
                var cookies = SetCookieHeaderValue.ParseList(ctx.Response.Headers.SetCookie.OfType<string>().ToArray());
                Assert.NotEmpty(cookies);
                Assert.All(cookies, cookie => Assert.Equal(browserOnHttps, cookie.Secure));
            });
    }
}
