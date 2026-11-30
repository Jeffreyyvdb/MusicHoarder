using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Download.Cookies;

namespace MusicHoarder.Api.Tests.Download.Cookies;

public class YouTubeCookieCheckerTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static readonly IReadOnlyList<YtCookie> SignedInCookies = NetscapeCookies.Parse(
        ".youtube.com\tTRUE\t/\tTRUE\t1893456000\tSID\tfake-sid\n" +
        ".youtube.com\tTRUE\t/\tTRUE\t1893456000\tSAPISID\tfake-sapisid\n").Cookies;

    [Fact]
    public void ParseConfig_ReadsLoginStateAndClientDetails()
    {
        var html = """<script>ytcfg.set({"INNERTUBE_API_KEY":"fake-key","INNERTUBE_CLIENT_VERSION":"2.20260101.00.00","LOGGED_IN":true});</script>""";

        var config = YouTubeCookieChecker.ParseConfig(html);

        Assert.Equal(new YouTubeConfig(true, "fake-key", "2.20260101.00.00"), config);
    }

    [Fact]
    public void ParseConfig_ReadsSignedOutAndMissing()
    {
        Assert.False(YouTubeCookieChecker.ParseConfig("""{"LOGGED_IN": false}""").LoggedIn);
        Assert.Null(YouTubeCookieChecker.ParseConfig("<html>consent</html>").LoggedIn);
    }

    [Fact]
    public void ParseAccount_ReadsSimpleTextAndRuns()
    {
        var json = """
            {"actions":[{"openPopupAction":{"popup":{"multiPageMenuRenderer":{"header":{"activeAccountHeaderRenderer":{
              "accountName":{"simpleText":"Fake Person"},
              "channelHandle":{"runs":[{"text":"@fake"},{"text":"handle"}]},
              "email":{"simpleText":"person@example.invalid"}
            }}}}}}]}
            """;

        var account = YouTubeCookieChecker.ParseAccount(json);

        Assert.Equal(new YouTubeAccount("Fake Person", "@fakehandle", "person@example.invalid"), account);
    }

    [Fact]
    public void ParseAccount_FindsTheRendererWherever()
    {
        var json = """[{"a":{"b":[{"activeAccountHeaderRenderer":{"accountName":{"runs":[{"text":"Only Name"}]}}}]}}]""";

        var account = YouTubeCookieChecker.ParseAccount(json);

        Assert.Equal(new YouTubeAccount("Only Name", null, null), account);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("""{"activeAccountHeaderRenderer":{}}""")]
    public void ParseAccount_IsNullWithoutAName(string json) =>
        Assert.Null(YouTubeCookieChecker.ParseAccount(json));

    [Fact]
    public void SapisidHash_IsTimestampAndSha1OfTheSignedString()
    {
        // sha1("1800000000 fake-sapisid https://www.youtube.com")
        var hash = YouTubeCookieChecker.SapisidHash("fake-sapisid", 1_800_000_000);

        Assert.StartsWith("1800000000_", hash);
        Assert.Matches("^1800000000_[0-9a-f]{40}$", hash);
    }

    [Fact]
    public async Task Check_SignedIn_ReadsTheAccount()
    {
        var handler = new StubHandler(request => request.Method == HttpMethod.Get
            ? Html("""{"LOGGED_IN":true,"INNERTUBE_API_KEY":"fake-key","INNERTUBE_CLIENT_VERSION":"2.1"}""")
            : Json("""{"x":{"activeAccountHeaderRenderer":{"accountName":{"simpleText":"Fake Person"}}}}"""));

        var check = await CreateChecker(handler).CheckAsync(SignedInCookies, force: false, CancellationToken.None);

        Assert.Equal(YouTubeSignInState.SignedIn, check.State);
        Assert.Equal("Fake Person", check.AccountName);
        var menu = handler.Requests.Single(r => r.Method == HttpMethod.Post);
        Assert.StartsWith("SAPISIDHASH 1800000000_", menu.Headers.GetValues("Authorization").Single());
        Assert.Contains("SID=fake-sid", handler.Requests[0].Headers.GetValues("Cookie").Single());
    }

    [Fact]
    public async Task Check_SignedIn_SurvivesAFailedAccountLookup()
    {
        var handler = new StubHandler(request => request.Method == HttpMethod.Get
            ? Html("""{"LOGGED_IN":true,"INNERTUBE_CLIENT_VERSION":"2.1"}""")
            : new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var check = await CreateChecker(handler).CheckAsync(SignedInCookies, force: false, CancellationToken.None);

        Assert.Equal(YouTubeSignInState.SignedIn, check.State);
        Assert.Null(check.AccountName);
    }

    [Fact]
    public async Task Check_SignedOut_DoesNotLookUpAnAccount()
    {
        var handler = new StubHandler(_ => Html("""{"LOGGED_IN":false}"""));

        var check = await CreateChecker(handler).CheckAsync(SignedInCookies, force: false, CancellationToken.None);

        Assert.Equal(YouTubeSignInState.SignedOut, check.State);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Check_IsUnknownOnHttpFailureWithoutLeakingCookieValues()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));

        var check = await CreateChecker(handler).CheckAsync(SignedInCookies, force: false, CancellationToken.None);

        Assert.Equal(YouTubeSignInState.Unknown, check.State);
        Assert.Contains("429", check.Error);
        Assert.DoesNotContain("fake-sid", check.Error);
    }

    [Fact]
    public async Task Check_AnswersFromTheCacheUntilForced()
    {
        var handler = new StubHandler(_ => Html("""{"LOGGED_IN":false}"""));
        var checker = CreateChecker(handler);

        await checker.CheckAsync(SignedInCookies, force: false, CancellationToken.None);
        await checker.CheckAsync(SignedInCookies, force: false, CancellationToken.None);
        Assert.Single(handler.Requests);

        await checker.CheckAsync(SignedInCookies, force: true, CancellationToken.None);
        Assert.Equal(2, handler.Requests.Count);
    }

    private static YouTubeCookieChecker CreateChecker(StubHandler handler) =>
        new(new StubFactory(handler), new FixedClock(Now), NullLogger<YouTubeCookieChecker>.Instance);

    private static HttpResponseMessage Html(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "text/html") };

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
