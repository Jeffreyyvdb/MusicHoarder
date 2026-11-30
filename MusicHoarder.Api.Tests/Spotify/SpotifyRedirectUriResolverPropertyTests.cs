using CsCheck;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Tests.Spotify;

public class SpotifyRedirectUriResolverPropertyTests
{
    private static readonly Gen<string> Host =
        Gen.Select(Gen.String[Gen.Char['a', 'z'], 2, 10], Gen.OneOf("", ":5142", ":3000", ":8443"),
            (name, port) => $"{name}.example{port}");

    private static readonly Gen<string> Origin =
        Gen.Select(Gen.OneOf("http", "https"), Host, (scheme, host) => $"{scheme}://{host}");

    [Fact]
    [Trait("Regression", "#57")]
    public void With_a_relay_configured_every_environment_sends_spotify_the_one_relay_uri()
    {
        Gen.Select(Origin, Gen.OneOf("", "/"), Gen.OneOf(Gen.Const(""), Origin), Gen.OneOf("http", "https"), Host)
            .Sample((relayOrigin, trailingSlash, redirectBase, requestScheme, requestHost) =>
            {
                var relay = $"{relayOrigin}/api/spotify/relay";
                var options = new SpotifyOptions { OAuthRelayUrl = relay + trailingSlash, OAuthRedirectBaseUrl = redirectBase };

                Assert.Equal(relay, SpotifyRedirectUriResolver.Resolve(options, requestScheme, requestHost));
            });
    }
}
