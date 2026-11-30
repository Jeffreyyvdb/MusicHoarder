using CsCheck;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Composition;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Auth;

public class ResolveRelyingPartyPropertyTests
{
    private static readonly Gen<string> Label = Gen.String[Gen.Char['a', 'z'], 2, 10];

    private static readonly Gen<string> Domain =
        Gen.Select(Label.Array[1, 2], Gen.OneOf("app", "com", "nl", "dev"),
            (labels, tld) => string.Join('.', labels) + "." + tld)
            .Where(d => !d.StartsWith("www.", StringComparison.Ordinal));

    private static readonly Gen<string> Port = Gen.OneOf(Gen.Const(""), Gen.Int[1025, 65000].Select(p => $":{p}"));

    [Fact]
    [Trait("Regression", "#136")]
    public void The_apex_and_www_hosts_are_both_allowed_whichever_one_is_configured()
    {
        Gen.Select(Domain, Port, Gen.Bool, Gen.Bool)
            .Sample((domain, port, configureWww, viaOrigins) =>
            {
                var apex = $"https://{domain}{port}";
                var www = $"https://www.{domain}{port}";
                var configured = configureWww ? www : apex;

                var (_, origins) = ServiceCollectionExtensions.ResolveRelyingParty(
                    viaOrigins ? new WebAuthnOptions { Origins = [configured] } : new WebAuthnOptions(),
                    new FrontendOptions { PublicBaseUrl = viaOrigins ? "" : configured });

                Assert.Contains(apex, origins);
                Assert.Contains(www, origins);
            });
    }
}
