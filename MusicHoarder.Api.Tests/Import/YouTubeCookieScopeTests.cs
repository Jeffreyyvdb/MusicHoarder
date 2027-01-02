using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download.Cookies;
using MusicHoarder.Api.Import;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Import;

/// <summary>
/// The instance's YouTube cookies sign yt-dlp in as whoever uploaded them, so a list read with them can be
/// that account's Liked videos or a private playlist. Only the library owner's reads and probes take them.
/// yt-dlp is pointed at a binary that does not exist: what matters is whether the jar was opened.
/// </summary>
public sealed class YouTubeCookieScopeTests
{
    private static readonly Microsoft.Extensions.Options.IOptions<MusicEnricherOptions> Options =
        Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/src",
            DestinationDirectory = "/dest",
            YtDlpPath = "/nonexistent/yt-dlp",
        });

    [Fact]
    public async Task A_playlist_read_takes_the_cookies_for_the_library_owner_alone()
    {
        var jar = new CountingJar();
        var reader = new YouTubePlaylistReader(Options, jar, NullLogger<YouTubePlaylistReader>.Instance);

        await reader.ReadAsync("PLrAXtmErZgOeiKm4sgNOknGvNjby9efdf", maxEntries: 1, TestUsers.FriendId, default);
        Assert.Equal(0, jar.Acquired);

        await reader.ReadAsync("PLrAXtmErZgOeiKm4sgNOknGvNjby9efdf", maxEntries: 1, WellKnownUsers.OwnerId, default);
        Assert.Equal(1, jar.Acquired);
    }

    [Fact]
    public async Task A_video_probe_takes_the_cookies_for_the_library_owner_alone()
    {
        var jar = new CountingJar();
        var resolver = new YouTubeMetadataResolver(Options, jar, NullLogger<YouTubeMetadataResolver>.Instance);

        await resolver.ProbeAsync("https://www.youtube.com/watch?v=dQw4w9WgXcQ", TestUsers.FriendId, default);
        Assert.Equal(0, jar.Acquired);

        await resolver.ProbeAsync("https://www.youtube.com/watch?v=dQw4w9WgXcQ", WellKnownUsers.OwnerId, default);
        Assert.Equal(1, jar.Acquired);
    }

    [Fact]
    public void Anonymous_yt_dlp_invocations_ignore_config_and_operator_extra_args()
    {
        var opts = new MusicEnricherOptions
        {
            SourceDirectory = "/src",
            DestinationDirectory = "/dest",
            YtDlpPath = "/nonexistent/yt-dlp",
            YtDlpExtraArgs = "--cookies /secret/c.txt --cookies-from-browser chrome --username=bob --password pw --netrc --config-locations /etc/yt.conf --extractor-args youtube:player_client=web",
        };

        var anon = MusicHoarder.Api.Download.YtDlpProcess.Create(opts, cookiesPath: "/secret/lease.txt", includeThrottle: false, anonymous: true);
        Assert.Equal(["--ignore-config", "--no-playlist", "--no-progress"], anon.ArgumentList);

        var owner = MusicHoarder.Api.Download.YtDlpProcess.Create(opts, cookiesPath: "/secret/lease.txt", includeThrottle: false);
        Assert.Contains("/secret/lease.txt", owner.ArgumentList);
        Assert.Contains("youtube:player_client=web", owner.ArgumentList);
    }

    [Fact]
    public void Lent_cookies_come_with_no_operator_argument_that_can_hide_a_videos_visibility()
    {
        var opts = new MusicEnricherOptions
        {
            SourceDirectory = "/src",
            DestinationDirectory = "/dest",
            YtDlpPath = "/nonexistent/yt-dlp",
            YtDlpExtraArgs = "--parse-metadata public:%(availability)s --proxy=http://proxy --match-filters duration<600 "
                + "--download-archive done.txt --extractor-args youtube:player_client=web --print title",
        };

        var lent = MusicHoarder.Api.Download.YtDlpProcess.CreateWithLentCookies(opts, "/lease.txt", includeThrottle: false);

        Assert.Equal(
            ["--ignore-config", "--no-playlist", "--no-progress", "--cookies", "/lease.txt",
                "--proxy=http://proxy", "--extractor-args", "youtube:player_client=web"],
            lent.ArgumentList);
    }

    private sealed class CountingJar : IYtDlpCookieJar
    {
        public int Acquired { get; private set; }

        public Task<YtDlpCookieLease?> AcquireAsync(CancellationToken ct)
        {
            Acquired++;
            return Task.FromResult<YtDlpCookieLease?>(null);
        }

        public Task<CookieSnapshot> GetSnapshotAsync(CancellationToken ct) =>
            Task.FromResult(new CookieSnapshot(CookieSource.None, [], null, null, null));

        public Task SaveUploadedAsync(IReadOnlyList<YtCookie> cookies, CancellationToken ct) => Task.CompletedTask;

        public Task<bool> DeleteUploadedAsync(CancellationToken ct) => Task.FromResult(false);
    }
}
