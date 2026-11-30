using MusicHoarder.Api.Download.Cookies;

namespace MusicHoarder.Api.Tests.Download.Cookies;

public class YouTubeCookieServiceTests
{
    private const string SignedIn =
        ".youtube.com\tTRUE\t/\tTRUE\t1893456000\tSID\tfake-sid\n" +
        ".youtube.com\tTRUE\t/\tTRUE\t1893456000\tSAPISID\tfake-sapisid\n";

    [Fact]
    public async Task Replace_RejectsAnEmptyOrUnreadableUpload()
    {
        var (service, jar, _) = Create();

        var result = await service.ReplaceAsync("nothing here", CancellationToken.None);

        Assert.Equal(YouTubeCookieReplaceOutcome.Invalid, result.Outcome);
        Assert.Empty(jar.Saved);
    }

    [Fact]
    public async Task Replace_RejectsAnExportWithoutYouTubeCookies()
    {
        var (service, jar, _) = Create();

        var result = await service.ReplaceAsync(".google.com\tTRUE\t/\tTRUE\t0\tNID\tfake\n", CancellationToken.None);

        Assert.Equal(YouTubeCookieReplaceOutcome.Invalid, result.Outcome);
        Assert.Contains("youtube.com", result.Error);
        Assert.Empty(jar.Saved);
    }

    [Fact]
    public async Task Replace_RejectsYouTubeCookiesThatAreNotSignedIn()
    {
        var (service, jar, _) = Create();

        var result = await service.ReplaceAsync(".youtube.com\tTRUE\t/\tTRUE\t0\tYSC\tfake\n", CancellationToken.None);

        Assert.Equal(YouTubeCookieReplaceOutcome.Invalid, result.Outcome);
        Assert.Contains("not signed in", result.Error);
        Assert.Empty(jar.Saved);
    }

    [Fact]
    public async Task Replace_RejectsAnOversizedUpload()
    {
        var (service, _, _) = Create();

        var result = await service.ReplaceAsync(new string('x', YouTubeCookieService.MaxContentChars + 1), CancellationToken.None);

        Assert.Equal(YouTubeCookieReplaceOutcome.Invalid, result.Outcome);
    }

    [Fact]
    public async Task Replace_KeepsTheOldCookiesWhenYouTubeSaysSignedOut()
    {
        var (service, jar, checker) = Create(YouTubeSignInState.SignedOut);

        var result = await service.ReplaceAsync(SignedIn, CancellationToken.None);

        Assert.Equal(YouTubeCookieReplaceOutcome.SignedOut, result.Outcome);
        Assert.Empty(jar.Saved);
        Assert.True(checker.LastForce);
    }

    [Theory]
    [InlineData(YouTubeSignInState.SignedIn)]
    [InlineData(YouTubeSignInState.Unknown)]
    public async Task Replace_SavesWhenSignedInOrWhenTheCheckCouldNotRun(YouTubeSignInState state)
    {
        var (service, jar, _) = Create(state);

        var result = await service.ReplaceAsync(SignedIn, CancellationToken.None);

        Assert.Equal(YouTubeCookieReplaceOutcome.Saved, result.Outcome);
        Assert.Single(jar.Saved);
        Assert.Equal("uploaded", result.Status!.Source);
        Assert.True(result.Status.HasSignIn);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1893456000), result.Status.SignInExpiresAtUtc);
    }

    [Fact]
    public async Task Status_HasNoCheckWhenThereAreNoCookies()
    {
        var (service, _, _) = Create();

        var status = await service.GetStatusAsync(forceCheck: false, CancellationToken.None);

        Assert.Equal("none", status.Source);
        Assert.Null(status.Check);
        Assert.False(status.HasSignIn);
    }

    [Fact]
    public async Task Status_CarriesNoCookieValues()
    {
        var (service, jar, _) = Create();
        await jar.SaveUploadedAsync(NetscapeCookies.Parse(SignedIn).Cookies, CancellationToken.None);

        var status = await service.GetStatusAsync(forceCheck: true, CancellationToken.None);

        var json = System.Text.Json.JsonSerializer.Serialize(status);
        Assert.DoesNotContain("fake-sid", json);
        Assert.DoesNotContain("fake-sapisid", json);
        Assert.Equal("signedIn", status.Check!.State);
    }

    private static (YouTubeCookieService Service, MemoryJar Jar, FakeChecker Checker) Create(
        YouTubeSignInState state = YouTubeSignInState.SignedIn)
    {
        var jar = new MemoryJar();
        var checker = new FakeChecker(state);
        return (new YouTubeCookieService(jar, checker), jar, checker);
    }

    private sealed class FakeChecker(YouTubeSignInState state) : IYouTubeCookieChecker
    {
        public bool LastForce { get; private set; }

        public Task<YouTubeCookieCheck> CheckAsync(IReadOnlyList<YtCookie> cookies, bool force, CancellationToken ct)
        {
            LastForce = force;
            return Task.FromResult(new YouTubeCookieCheck(state, DateTimeOffset.UnixEpoch, null, null, null, null));
        }
    }

    private sealed class MemoryJar : IYtDlpCookieJar
    {
        private IReadOnlyList<YtCookie>? _cookies;

        public List<IReadOnlyList<YtCookie>> Saved { get; } = [];

        public Task<YtDlpCookieLease?> AcquireAsync(CancellationToken ct) => Task.FromResult<YtDlpCookieLease?>(null);

        public Task<CookieSnapshot> GetSnapshotAsync(CancellationToken ct) => Task.FromResult(_cookies is null
            ? new CookieSnapshot(CookieSource.None, [], null, null, null)
            : new CookieSnapshot(CookieSource.Uploaded, _cookies, DateTime.UtcNow, null, null));

        public Task SaveUploadedAsync(IReadOnlyList<YtCookie> cookies, CancellationToken ct)
        {
            Saved.Add(cookies);
            _cookies = cookies;
            return Task.CompletedTask;
        }

        public Task<bool> DeleteUploadedAsync(CancellationToken ct)
        {
            var had = _cookies is not null;
            _cookies = null;
            return Task.FromResult(had);
        }
    }
}
