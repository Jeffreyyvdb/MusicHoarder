using CsCheck;
using Microsoft.AspNetCore.Http;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Endpoints;

public class FrontendUrlResolverPropertyTests
{
    private static readonly Gen<string> Origin = Gen.Select(
        Gen.OneOf("http", "https"), Gen.String[Gen.Char['a', 'z'], 1, 10], Gen.OneOf("", ":8080", "/"),
        (scheme, host, tail) => $"{scheme}://{host}.example{tail}");

    private static readonly Gen<string?> MaybeOrigin = Gen.Select(Gen.Int[0, 3], Origin, (roll, origin) => roll == 0 ? null : (string?)origin);

    [Fact]
    [Trait("Regression", "a5335a2f")]
    public void A_sign_in_link_base_comes_only_from_configuration_never_from_the_request()
    {
        Gen.Select(Gen.OneOf<string?>(null, "", "  ", "https://music.example.com", "https://music.example.com/", " https://music.example.com/ "),
                MaybeOrigin, MaybeOrigin, Gen.String[Gen.Char['a', 'z'], 1, 10])
            .Sample((configured, origin, referer, host) =>
            {
                var ctx = new DefaultHttpContext();
                ctx.Request.Scheme = "https";
                ctx.Request.Host = new HostString(host + ".attacker");
                if (origin is not null) ctx.Request.Headers.Origin = origin;
                if (referer is not null) ctx.Request.Headers.Referer = referer + "/login";

                var resolved = FrontendUrlResolver.Resolve(ctx, new FrontendOptions { PublicBaseUrl = configured! });

                Assert.Equal(string.IsNullOrWhiteSpace(configured) ? "" : "https://music.example.com", resolved);
            });
    }

    [Fact]
    public void NormalizePublicBaseUrl_trims_whitespace_and_a_trailing_slash()
    {
        Assert.Equal("", FrontendUrlResolver.NormalizePublicBaseUrl(null));
        Assert.Equal("", FrontendUrlResolver.NormalizePublicBaseUrl("  "));
        Assert.Equal("https://music.example.com", FrontendUrlResolver.NormalizePublicBaseUrl(" https://music.example.com/ "));
    }

    [Fact]
    public void Spotify_and_scrobbling_endpoints_do_not_keep_a_private_PublicBaseUrl_normalizer()
    {
        const System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly;

        Assert.Null(typeof(SpotifyEndpoints).GetMethod("NormalizePublicBaseUrl", flags));
        Assert.Null(typeof(ScrobblingEndpoints).GetMethod("NormalizePublicBaseUrl", flags));
        Assert.NotNull(typeof(FrontendUrlResolver).GetMethod(
            "NormalizePublicBaseUrl",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static));
    }
}
