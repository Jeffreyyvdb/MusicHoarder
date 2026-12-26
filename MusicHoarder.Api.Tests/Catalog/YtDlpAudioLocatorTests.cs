using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Catalog;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Download.Cookies;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Catalog;

/// <summary>Opening a chosen video with the library owner's cookies, for an account that is not theirs.</summary>
public sealed class YtDlpAudioLocatorTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("mh-locator-").FullName;

    public void Dispose() => Directory.Delete(dir, recursive: true);

    /// <summary>yt-dlp as a script: <paramref name="withCookies"/> runs when it got cookies, else <paramref name="anonymous"/>.</summary>
    private YtDlpAudioLocator Locator(string withCookies, string anonymous, string? extraArgs = null, bool jar = true)
    {
        var script = Path.Combine(dir, "yt-dlp");
        File.WriteAllText(script, $"""
            #!/bin/sh
            for arg in "$@"; do case "$arg" in --cookies|--cookies-from-browser) signed_in=1;; esac; done
            if [ -n "$signed_in" ]; then
              {withCookies}
            else
              {anonymous}
            fi
            """);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        return new YtDlpAudioLocator(
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "/source",
                DestinationDirectory = "/dest",
                YtDlpPath = script,
                YtDlpExtraArgs = extraArgs ?? "",
            }),
            new OwnersCookies(jar ? Path.Combine(dir, "cookies.txt") : null), new NoSongs(), NullLogger<YtDlpAudioLocator>.Instance);
    }

    private static string Prints(string host, string availability) =>
        $"printf '%s\\n' 'https://{host}.googlevideo.com/videoplayback?mime=audio%2Fmp4' '{availability}' '1798322546'";

    private static readonly CatalogVideo Video = new("vid12345678", "Artist - Song", 200_000);

    [Theory]
    [InlineData("public")]
    [InlineData("unlisted")]
    [InlineData("needs_auth")]
    public async Task AVideoOpenToEverybody_IsOpenedWithTheCookies(string availability)
    {
        var audio = await Locator(Prints("signedin", availability), Prints("anonymous", "public")).OpenAsync(Video, default);

        Assert.StartsWith("https://signedin.", audio.StreamUrl);
        Assert.Equal(1798322546, audio.AvailableAt?.ToUnixTimeSeconds());
    }

    [Theory]
    [InlineData("private")]
    [InlineData("subscriber_only")]
    [InlineData("premium_only")]
    [InlineData("NA")]
    public async Task AVideoOnlyTheOwnerMaySee_IsGoneForEverybody(string availability)
    {
        var locator = Locator(Prints("signedin", availability), "echo 'ERROR: [youtube] x: Private video. Sign in' >&2; exit 1");

        var ex = await Assert.ThrowsAsync<CatalogResolveException>(() => locator.OpenAsync(Video, default));

        Assert.Equal(CatalogResolveFailure.VideoGone, ex.Kind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALoginInTheExtraArguments_OpensNoPrivateVideoEither(bool jar)
    {
        var locator = Locator(Prints("signedin", "private"), "echo 'ERROR: [youtube] x: Private video. Sign in' >&2; exit 1",
            extraArgs: "--cookies-from-browser firefox", jar: jar);

        var ex = await Assert.ThrowsAsync<CatalogResolveException>(() => locator.OpenAsync(Video, default));

        Assert.Equal(CatalogResolveFailure.VideoGone, ex.Kind);
    }

    [Fact]
    public async Task AVideoWhoseVisibilityIsUnknown_PlaysWhenItOpensAnonymously()
    {
        var audio = await Locator(Prints("signedin", "NA"), Prints("anonymous", "NA")).OpenAsync(Video, default);

        Assert.StartsWith("https://anonymous.", audio.StreamUrl);
    }

    private sealed class OwnersCookies(string? path) : IYtDlpCookieJar
    {
        public Task<YtDlpCookieLease?> AcquireAsync(CancellationToken ct)
        {
            if (path is null) return Task.FromResult<YtDlpCookieLease?>(null);
            File.WriteAllText(path, "# Netscape HTTP Cookie File\n");
            return Task.FromResult<YtDlpCookieLease?>(new YtDlpCookieLease(path, _ => Task.CompletedTask));
        }

        public Task<CookieSnapshot> GetSnapshotAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SaveUploadedAsync(IReadOnlyList<YtCookie> cookies, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> DeleteUploadedAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class NoSongs : IYouTubeMusicSearch
    {
        public Task<CatalogVideo?> FindAsync(DeezerCatalogTrack track, IReadOnlySet<string> rejected, CancellationToken ct) => Task.FromResult<CatalogVideo?>(null);
    }
}
