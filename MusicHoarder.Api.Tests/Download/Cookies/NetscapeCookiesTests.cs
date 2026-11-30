using MusicHoarder.Api.Download.Cookies;

namespace MusicHoarder.Api.Tests.Download.Cookies;

public class NetscapeCookiesTests
{
    private const string SignedInJar =
        "# Netscape HTTP Cookie File\n" +
        "# a comment\n" +
        "\n" +
        ".youtube.com\tTRUE\t/\tTRUE\t1893456000\tSID\tfake-sid\n" +
        "#HttpOnly_.youtube.com\tTRUE\t/\tTRUE\t1893456000\t__Secure-3PAPISID\tfake-papisid\n" +
        ".youtube.com\tTRUE\t/\tTRUE\t1800000000\tSAPISID\tfake-sapisid\n" +
        ".youtube.com\tTRUE\t/\tFALSE\t0\tVISITOR_INFO1_LIVE\tfake-visitor\n" +
        ".google.com\tTRUE\t/\tTRUE\t1893456000\tNID\tfake-nid\n" +
        ".example.org\tTRUE\t/\tTRUE\t1893456000\ttracker\tfake-other\n";

    [Fact]
    public void Parse_Netscape_KeepsYouTubeAndGoogleOnly()
    {
        var result = NetscapeCookies.Parse(SignedInJar);

        Assert.True(result.Ok);
        Assert.Equal(5, result.Cookies.Count);
        Assert.DoesNotContain(result.Cookies, c => c.Domain.Contains("example.org"));
    }

    [Fact]
    public void Parse_Netscape_ReadsHttpOnlyPrefixAndExpiry()
    {
        var cookies = NetscapeCookies.Parse(SignedInJar).Cookies;

        var papisid = cookies.Single(c => c.Name == "__Secure-3PAPISID");
        Assert.True(papisid.HttpOnly);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1893456000), papisid.ExpiresUtc);
        Assert.Equal(".youtube.com", papisid.Domain);

        Assert.False(cookies.Single(c => c.Name == "SID").HttpOnly);
        Assert.Null(cookies.Single(c => c.Name == "VISITOR_INFO1_LIVE").ExpiresUtc);
    }

    [Fact]
    public void Parse_Json_ReadsCookieEditorExport()
    {
        const string json = """
            [
              {"domain": ".youtube.com", "name": "SID", "value": "fake-sid", "path": "/", "secure": true,
               "httpOnly": false, "hostOnly": false, "expirationDate": 1893456000.5},
              {"domain": "www.youtube.com", "name": "YSC", "value": "fake-ysc", "path": "/", "secure": true,
               "httpOnly": true, "hostOnly": true, "session": true},
              {"domain": "other.example", "name": "x", "value": "y", "path": "/"}
            ]
            """;

        var result = NetscapeCookies.Parse(json);

        Assert.True(result.Ok);
        Assert.Equal(2, result.Cookies.Count);
        var sid = result.Cookies.Single(c => c.Name == "SID");
        Assert.True(sid.IncludeSubdomains);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1893456000), sid.ExpiresUtc);
        var ysc = result.Cookies.Single(c => c.Name == "YSC");
        Assert.False(ysc.IncludeSubdomains);
        Assert.True(ysc.HttpOnly);
        Assert.Null(ysc.ExpiresUtc);
    }

    [Fact]
    public void Parse_Json_SkipsCookiesThatWouldBreakANetscapeLine()
    {
        const string json = """[{"domain": ".youtube.com", "name": "SID", "value": "a\tb", "path": "/"}]""";

        var result = NetscapeCookies.Parse(json);

        Assert.False(result.Ok);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n")]
    [InlineData("not a cookie file")]
    [InlineData("[1, 2")]
    [InlineData(".example.org\tTRUE\t/\tTRUE\t0\tx\ty\n")]
    public void Parse_ReportsAnErrorWhenNothingUsableIsFound(string text)
    {
        var result = NetscapeCookies.Parse(text);

        Assert.False(result.Ok);
        Assert.Empty(result.Cookies);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Theory]
    [InlineData("youtube.com", true)]
    [InlineData(".youtube.com", true)]
    [InlineData("music.youtube.com", true)]
    [InlineData("notyoutube.com", false)]
    [InlineData("youtube.com.evil.example", false)]
    public void IsYouTube_MatchesTheDomainAndItsSubdomainsOnly(string domain, bool expected) =>
        Assert.Equal(expected, NetscapeCookies.IsYouTube(domain));

    [Fact]
    public void HasSignIn_NeedsAnApiSidAndASessionIdOnYouTube()
    {
        Assert.True(NetscapeCookies.HasSignIn(NetscapeCookies.Parse(SignedInJar).Cookies));

        var anonymous = NetscapeCookies.Parse(
            ".youtube.com\tTRUE\t/\tTRUE\t0\tVISITOR_INFO1_LIVE\tfake\n.youtube.com\tTRUE\t/\tTRUE\t0\tYSC\tfake\n").Cookies;
        Assert.False(NetscapeCookies.HasSignIn(anonymous));

        var googleOnly = NetscapeCookies.Parse(
            ".google.com\tTRUE\t/\tTRUE\t0\tSID\tfake\n.google.com\tTRUE\t/\tTRUE\t0\tSAPISID\tfake\n").Cookies;
        Assert.False(NetscapeCookies.HasSignIn(googleOnly));
    }

    [Fact]
    public void SignInExpiry_IsTheEarliestSignInCookieAndNullForSessionOnly()
    {
        var cookies = NetscapeCookies.Parse(SignedInJar).Cookies;

        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1800000000), NetscapeCookies.SignInExpiry(cookies));

        var session = NetscapeCookies.Parse(".youtube.com\tTRUE\t/\tTRUE\t0\tSID\tfake\n").Cookies;
        Assert.Null(NetscapeCookies.SignInExpiry(session));
    }

    [Fact]
    public void Serialize_RoundTripsThroughParse()
    {
        var cookies = NetscapeCookies.Parse(SignedInJar).Cookies;

        var again = NetscapeCookies.Parse(NetscapeCookies.Serialize(cookies));

        Assert.True(again.Ok);
        Assert.Equal(cookies, again.Cookies);
    }

    [Fact]
    public void SameCookies_IgnoresOrderButNotValues()
    {
        var cookies = NetscapeCookies.Parse(SignedInJar).Cookies;

        Assert.True(NetscapeCookies.SameCookies(cookies, cookies.Reverse()));
        Assert.False(NetscapeCookies.SameCookies(cookies, cookies.Select(c => c.Name == "SID" ? c with { Value = "rotated" } : c)));
        Assert.False(NetscapeCookies.SameCookies(cookies, cookies.Skip(1)));
    }

    [Fact]
    public void CookieHeader_HoldsLiveYouTubeCookiesOnly()
    {
        var cookies = NetscapeCookies.Parse(SignedInJar).Cookies;
        var now = DateTimeOffset.FromUnixTimeSeconds(1850000000);

        var header = NetscapeCookies.CookieHeader(cookies, now);

        Assert.NotNull(header);
        Assert.Contains("SID=fake-sid", header);
        Assert.Contains("VISITOR_INFO1_LIVE=fake-visitor", header);
        Assert.DoesNotContain("SAPISID=fake-sapisid", header); // expired at 1800000000
        Assert.DoesNotContain("NID=", header);
    }
}
