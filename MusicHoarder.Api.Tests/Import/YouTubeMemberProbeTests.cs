using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Import;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Download;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Tests.Import;

/// <summary>
/// Reading a pasted video for a member against a stand-in yt-dlp: without a login first, and with the
/// instance's cookies only after YouTube's bot check.
/// </summary>
public sealed class YouTubeMemberProbeTests : IDisposable
{
    private const string Url = "https://www.youtube.com/watch?v=dQw4w9WgXcQ";
    private const string BotCheck = "echo 'ERROR: [youtube] dQw4w9WgXcQ: Sign in to confirm you’re not a bot. Use --cookies' >&2; exit 1";

    private readonly string dir = Directory.CreateTempSubdirectory("mh-probe-").FullName;

    public void Dispose() => Directory.Delete(dir, recursive: true);

    [Theory]
    [InlineData("public")]
    [InlineData("unlisted")]
    [InlineData("needs_auth")]
    public async Task A_bot_check_is_retried_with_the_cookies_for_a_video_open_to_everybody(string availability)
    {
        var (resolver, jar) = Resolver(anonymous: BotCheck, signedIn: Video($"\"{availability}\""));

        var outcome = await resolver.ProbeAsync(Url, TestUsers.FriendId);

        Assert.Equal("Secret Song", outcome.Result?.Title);
        Assert.Equal(1, jar.Acquired);
        Assert.Equal(["anonymous", "signed-in"], Calls());
    }

    [Theory]
    [InlineData("\"private\"")]
    [InlineData("\"premium_only\"")]
    [InlineData("\"subscriber_only\"")]
    [InlineData("\"something_new\"")]
    [InlineData("null")]
    [InlineData(null)]
    public async Task A_video_not_known_to_be_open_is_refused_without_naming_it(string? availability)
    {
        var (resolver, _) = Resolver(anonymous: BotCheck, signedIn: Video(availability));

        var outcome = await resolver.ProbeAsync(Url, TestUsers.FriendId);

        Assert.Equal(YouTubeProbeOutcome.Failed(YtDlpErrors.NotOpenToEverybody, null), outcome);
        // The same sentence as for a video the cookies cannot open either.
        Assert.Equal(
            MemberRequests.UnreadableVideo(YouTubeProbeOutcome.Failed(null, "ERROR: [youtube] x: Private video")),
            MemberRequests.UnreadableVideo(outcome));
        Assert.Contains("private", MemberRequests.UnreadableVideo(outcome));
    }

    [Theory]
    [InlineData("echo 'ERROR: [youtube] x: Private video. Sign in if you have been granted access' >&2; exit 1")]
    [InlineData("echo 'ERROR: [youtube] x: Sign in to confirm your age' >&2; exit 1")]
    public async Task Another_failure_is_not_retried_with_the_cookies(string anonymous)
    {
        var (resolver, jar) = Resolver(anonymous, signedIn: Video("\"public\""));

        Assert.False((await resolver.ProbeAsync(Url, TestUsers.FriendId)).Ok);
        Assert.Equal(0, jar.Acquired);
        Assert.Equal(["anonymous"], Calls());
    }

    [Fact]
    public async Task A_video_that_opens_without_a_login_never_touches_the_cookies()
    {
        var (resolver, jar) = Resolver(anonymous: Video(null), signedIn: "exit 1");

        Assert.True((await resolver.ProbeAsync(Url, TestUsers.FriendId)).Ok);
        Assert.Equal(0, jar.Acquired);
        Assert.Equal(["anonymous"], Calls());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_bot_check_the_cookies_do_not_pass_reads_as_a_block(bool hasCookies)
    {
        var (resolver, _) = Resolver(anonymous: BotCheck, signedIn: BotCheck, hasCookies);

        var outcome = await resolver.ProbeAsync(Url, TestUsers.FriendId);

        Assert.Equal(MemberRequests.YouTubeBlocked, MemberRequests.UnreadableVideo(outcome));
        Assert.Equal(hasCookies ? 2 : 1, Calls().Length);
    }

    [Fact]
    public async Task The_library_owner_still_reads_their_private_video_in_one_signed_in_run()
    {
        var (resolver, jar) = Resolver(anonymous: BotCheck, signedIn: Video("\"private\""));

        Assert.True((await resolver.ProbeAsync(Url, WellKnownUsers.OwnerId)).Ok);
        Assert.Equal(1, jar.Acquired);
        Assert.Equal(["signed-in"], Calls());
    }

    private static string Video(string? availability) =>
        "echo '{\"title\":\"Secret Song\",\"uploader\":\"Somebody\",\"duration\":200"
        + (availability is null ? "" : $",\"availability\":{availability}") + "}'";

    private string[] Calls() => File.ReadAllLines(Path.Combine(dir, "calls.log"));

    private (YouTubeMetadataResolver Resolver, LendingCookieJar Jar) Resolver(
        string anonymous, string signedIn, bool hasCookies = true)
    {
        var script = Path.Combine(dir, "yt-dlp");
        File.WriteAllText(script, $"""
            #!/bin/sh
            case " $* " in
              *" --cookies "*)
                echo signed-in >> '{dir}/calls.log'
                {signedIn}
                ;;
              *)
                echo anonymous >> '{dir}/calls.log'
                {anonymous}
                ;;
            esac
            """);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var jar = new LendingCookieJar(hasCookies ? Path.Combine(dir, "cookies.txt") : null);
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
            YtDlpPath = script,
        });
        return (new YouTubeMetadataResolver(options, jar, NullLogger<YouTubeMetadataResolver>.Instance), jar);
    }
}
