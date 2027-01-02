using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.CleanEdits;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Download.Cookies;
using MusicHoarder.Api.Options;
using static MusicHoarder.Api.Tests.Download.YtDlpProcessTests;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>
/// <see cref="YtDlpDownloadProvider.DownloadAsync"/> end to end against a stand-in yt-dlp: a shell script
/// that answers the flat search with canned results, "downloads" by writing a file, and logs every call.
/// </summary>
public sealed class YtDlpDownloadRunTests : IDisposable
{
    private const string MakeHerSaySearch = """
        {"entries":[
          {"id":"Xt22KvnRSL4","title":"Kid Cudi - Make Her Say (Clean Version) ft. Kanye West, Common","ie_key":"Youtube"},
          {"id":"N4yOHlNKcxs","title":"Kid Cudi - Make Her Say (Dirty Official Video)","ie_key":"Youtube"}
        ]}
        """;

    private readonly string tempDir = Directory.CreateTempSubdirectory("ytdlp-run-").FullName;
    private string CallLog => Path.Combine(tempDir, "calls.log");
    private string DownloadDir => Path.Combine(tempDir, "downloads");

    [Fact]
    public async Task Search_SkipsTheCleanEdit_AndDownloadsTheOriginalByItsWatchUrl()
    {
        var provider = Provider(search: Answer(MakeHerSaySearch), download: WritesAudio);

        var result = await provider.DownloadAsync(Request(), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Equal("N4yOHlNKcxs", result.SourceId);
        Assert.True(File.Exists(result.FilePath));
        var calls = Calls();
        Assert.Equal(2, calls.Length);
        Assert.Contains("ytsearch10:Kid Cudi Make Her Say", calls[0]);
        Assert.EndsWith("https://www.youtube.com/watch?v=N4yOHlNKcxs", calls[1]);
    }

    [Fact]
    public async Task Search_WithOnlyCleanEdits_IsMissing_AndDownloadsNothing()
    {
        var provider = Provider(
            search: Answer("""{"entries":[{"id":"a","title":"Make Her Say (Clean)"},{"id":"b","title":"Make Her Say [Edited]"}]}"""),
            download: WritesAudio);

        var result = await provider.DownloadAsync(Request(), CancellationToken.None);

        Assert.True(result.NotFound);
        Assert.True(result.FallsThrough);
        Assert.Single(Calls());
    }

    [Theory]
    [InlineData("echo 'ERROR: [youtube:search] something broke' >&2; exit 1")]
    [InlineData("exit 137")]
    public async Task Search_ThatCrashes_FailsInsteadOfReportingNoResults(string search)
    {
        var provider = Provider(search, download: WritesAudio);

        var result = await provider.DownloadAsync(Request(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.False(result.NotFound);
        Assert.False(result.FallsThrough);
        Assert.Single(Calls());
    }

    [Fact]
    public async Task Search_WithNoResults_IsMissing()
    {
        var provider = Provider(search: Answer("""{"entries":[]}"""), download: WritesAudio);

        var result = await provider.DownloadAsync(Request(), CancellationToken.None);

        Assert.True(result.NotFound);
        Assert.Single(Calls());
    }

    [Fact]
    public async Task PastedUrl_IsDownloadedAsIs_WithoutASearch()
    {
        var provider = Provider(search: "exit 1", download: WritesAudio);

        var result = await provider.DownloadAsync(
            Request() with { SourceUrl = "https://www.youtube.com/watch?v=dQw4w9WgXcQ" }, CancellationToken.None);

        Assert.True(result.Success, result.Error);
        var call = Assert.Single(Calls());
        Assert.EndsWith("https://www.youtube.com/watch?v=dQw4w9WgXcQ", call);
    }

    [Fact]
    public async Task Member_download_does_not_send_operator_credentials()
    {
        var provider = Provider(search: "exit 1", download: "exit 1",
            cookieJar: new NoOperatorCookies(), extraArgs: "--cookies operator.txt --netrc");
        var request = Request() with
        {
            IsLibraryOwner = false,
            SourceUrl = "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
        };

        Assert.False((await provider.DownloadAsync(request, default)).Success);
        var call = Assert.Single(Calls());
        Assert.Contains("--ignore-config", call);
        Assert.DoesNotContain("operator.txt", call);
        Assert.DoesNotContain("--netrc", call);
    }

    private const string BotCheck = "echo 'ERROR: [youtube] x: Sign in to confirm you’re not a bot. Use --cookies' >&2; exit 1";

    /// <summary>YouTube's bot check without cookies; with them, <paramref name="signedIn"/>.</summary>
    private static string BotCheckUnlessSignedIn(string signedIn) => $"""
        case " $args " in
          *" --cookies "*) ;;
          *) {BotCheck} ;;
        esac
        {signedIn}
        """;

    /// <summary>A yt-dlp that downloads whatever the video's availability, as when other filters widen ours.</summary>
    private static string WritesAudioOf(string availability) => $"{WritesAudio}\necho '{availability}'";

    private DownloadRequest MemberRequest(bool pasted = true) => Request() with
    {
        IsLibraryOwner = false,
        SourceUrl = pasted ? "https://www.youtube.com/watch?v=dQw4w9WgXcQ" : null,
    };

    private LendingCookieJar Jar() => new(Path.Combine(tempDir, "cookies.txt"));

    [Theory]
    [InlineData("public")]
    [InlineData("unlisted")]
    [InlineData("needs_auth")]
    public async Task Member_download_passes_the_bot_check_with_the_cookies(string availability)
    {
        var jar = Jar();
        var provider = Provider(search: "exit 1", download: BotCheckUnlessSignedIn(WritesAudioOf(availability)), cookieJar: jar);

        var result = await provider.DownloadAsync(MemberRequest(), default);

        Assert.True(result.Success, result.Error);
        Assert.Equal("dQw4w9WgXcQ", result.SourceId);
        Assert.Equal(1, jar.Acquired);
        var calls = Calls();
        Assert.Equal(2, calls.Length);
        Assert.Contains("--ignore-config", calls[0]);
        Assert.DoesNotContain("--cookies", calls[0]);
        Assert.Contains(
            "--match-filters availability=public --match-filters availability=unlisted --match-filters availability=needs_auth",
            calls[1]);
    }

    [Theory]
    [InlineData("private")]
    [InlineData("premium_only")]
    [InlineData("subscriber_only")]
    [InlineData("something_new")]
    [InlineData("NA")]
    [InlineData("")]
    public async Task Member_download_refuses_and_deletes_a_video_not_known_to_be_open(string availability)
    {
        var provider = Provider(search: "exit 1", download: BotCheckUnlessSignedIn(WritesAudioOf(availability)), cookieJar: Jar());

        var result = await provider.DownloadAsync(MemberRequest(), default);

        Assert.Equal(DownloadResult.Failed(YtDlpErrors.NotOpenToEverybody), result);
        Assert.Empty(Directory.EnumerateFiles(DownloadDir));
    }

    [Fact]
    public async Task Member_download_skipped_by_the_filter_is_refused_without_naming_the_video()
    {
        var provider = Provider(search: "exit 1",
            download: BotCheckUnlessSignedIn("echo 'Secret Song does not pass filter' >&2"), cookieJar: Jar());

        var result = await provider.DownloadAsync(MemberRequest(), default);

        Assert.Equal(DownloadResult.Failed(YtDlpErrors.NotOpenToEverybody), result);
    }

    [Fact]
    public async Task Member_search_stays_without_cookies_when_its_pick_needs_them()
    {
        var provider = Provider(search: Answer(MakeHerSaySearch), download: BotCheckUnlessSignedIn(WritesAudioOf("public")), cookieJar: Jar());

        var result = await provider.DownloadAsync(MemberRequest(pasted: false), default);

        Assert.True(result.Success, result.Error);
        var calls = Calls();
        Assert.Equal(3, calls.Length);
        Assert.Contains("ytsearch10:", calls[0]);
        Assert.DoesNotContain("--cookies", calls[0]);
        Assert.EndsWith("watch?v=N4yOHlNKcxs", calls[2]);
    }

    [Fact]
    public async Task Member_download_that_works_without_a_login_never_touches_the_cookies()
    {
        var jar = Jar();
        var provider = Provider(search: "exit 1", download: WritesAudio, cookieJar: jar);

        Assert.True((await provider.DownloadAsync(MemberRequest(), default)).Success);
        Assert.Equal(0, jar.Acquired);
        Assert.Single(Calls());
    }

    [Fact]
    public async Task Member_download_the_cookies_do_not_help_reports_the_bot_check()
    {
        var provider = Provider(search: "exit 1", download: BotCheck, cookieJar: Jar());

        var result = await provider.DownloadAsync(MemberRequest(), default);

        Assert.False(result.FallsThrough);
        Assert.True(YtDlpErrors.LooksLikeBotCheck(result.Error));
        Assert.Equal(2, Calls().Length);
    }

    [Fact]
    public async Task Library_owner_download_is_signed_in_from_the_start_and_not_filtered()
    {
        var provider = Provider(search: "exit 1", download: BotCheckUnlessSignedIn(WritesAudio), cookieJar: Jar());

        var result = await provider.DownloadAsync(MemberRequest() with { IsLibraryOwner = true }, default);

        Assert.True(result.Success, result.Error);
        Assert.DoesNotContain("availability", Assert.Single(Calls()));
    }

    [Fact]
    public async Task Download_Cancellation_KillsTheProcessTree()
    {
        var pidFile = Path.Combine(tempDir, "download.pid");
        var childPidFile = Path.Combine(tempDir, "child.pid");
        var provider = Provider(
            search: "exit 1",
            download: $$"""
                sleep 300 &
                echo $! > '{{childPidFile}}'
                echo $$ > '{{pidFile}}'
                wait
                """);
        var request = Request() with { SourceUrl = "https://www.youtube.com/watch?v=dQw4w9WgXcQ" };
        using var cts = new CancellationTokenSource();

        var downloadTask = provider.DownloadAsync(request, cts.Token);

        var startDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        int pid = 0, childPid = 0;
        while (DateTime.UtcNow < startDeadline)
        {
            if (TryReadPid(pidFile, out pid) && TryReadPid(childPidFile, out childPid))
                break;
            await Task.Delay(25);
        }
        Assert.True(pid > 0 && childPid > 0, "stand-in yt-dlp did not record its pids before timeout");

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloadTask);

        var killDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while ((IsRunning(pid) || IsRunning(childPid)) && DateTime.UtcNow < killDeadline)
            await Task.Delay(50);

        Assert.False(IsRunning(pid), "yt-dlp kept running after DownloadAsync was cancelled");
        Assert.False(IsRunning(childPid), "yt-dlp child process kept running after DownloadAsync was cancelled");
    }

    [Fact]
    public async Task Download_IncludesSleepThrottleFlags_WhenConfigured()
    {
        var provider = Provider(
            search: "exit 1",
            download: WritesAudio,
            downloadSleepSeconds: 2,
            downloadMaxSleepSeconds: 5);
        var request = Request() with { SourceUrl = "https://www.youtube.com/watch?v=dQw4w9WgXcQ" };

        var result = await provider.DownloadAsync(request, CancellationToken.None);

        Assert.True(result.Success, result.Error);
        var call = Assert.Single(Calls());
        Assert.Contains("--sleep-interval 2", call);
        Assert.Contains("--max-sleep-interval 5", call);
    }

    [Fact]
    public async Task Download_RetriesWithoutCookies_OnCookieGatedFormatFailure_PreservingOwnerExtraArgs()
    {
        var cookieFile = Path.Combine(tempDir, "cookies.txt");
        File.WriteAllText(cookieFile, "# Netscape HTTP Cookie File\n");
        var provider = Provider(
            search: "exit 1",
            download: $$"""
                case " $args " in
                  *" --cookies "*)
                    echo 'ERROR: [youtube] dQw4w9WgXcQ: Requested format is not available. Use --list-formats for a list of available formats' >&2
                    exit 1
                    ;;
                esac
                {{WritesAudio}}
                """,
            cookieJar: new FixedCookieJar(cookieFile),
            extraArgs: "--extractor-args youtube:player_client=web");
        var request = Request() with { SourceUrl = "https://www.youtube.com/watch?v=dQw4w9WgXcQ" };

        var result = await provider.DownloadAsync(request, CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Equal("dQw4w9WgXcQ", result.SourceId);
        Assert.True(File.Exists(result.FilePath));
        var calls = Calls();
        Assert.Equal(2, calls.Length);
        Assert.Contains($"--cookies {cookieFile}", calls[0]);
        Assert.Contains("--extractor-args youtube:player_client=web", calls[0]);
        Assert.DoesNotContain("--ignore-config", calls[0]);
        Assert.DoesNotContain("--cookies", calls[1]);
        Assert.Contains("--extractor-args youtube:player_client=web", calls[1]);
        Assert.DoesNotContain("--ignore-config", calls[1]);
    }

    private const string ThreeEditions = """
        {"entries":[
          {"id":"unlabelled1","title":"Kid Cudi - Make Her Say","duration":217},
          {"id":"cleanlabel1","title":"Kid Cudi - Make Her Say (Clean Version)","duration":216},
          {"id":"longvideo01","title":"Kid Cudi - Make Her Say (Explicit Video)","duration":240},
          {"id":"explicit001","title":"Kid Cudi - Make Her Say (Explicit)","duration":215},
          {"id":"unlabelled2","title":"Kid Cudi - Make Her Say","duration":214}
        ]}
        """;

    private static UpgradeFloor CleanEdit(AudioCodecTier tier, RejectCleanDownload check) => new(tier, 0, check);

    [Fact]
    public async Task Clean_edit_is_replaced_by_the_first_upload_that_passes_the_check()
    {
        var provider = Provider(search: Answer(ThreeEditions), download: WritesAudio);
        var checks = 0;

        var result = await provider.DownloadBetterAsync(
            Request(),
            CleanEdit(AudioCodecTier.Lossy, (_, _) => Task.FromResult(++checks == 1 ? "also clean" : null)),
            CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Equal("unlabelled1", result.SourceId);
        var calls = Calls();
        Assert.Equal(3, calls.Length);
        Assert.Contains("ytsearch10:Kid Cudi Make Her Say explicit", calls[0]);
        Assert.EndsWith("watch?v=explicit001", calls[1]);
        Assert.EndsWith("watch?v=unlabelled1", calls[2]);
    }

    [Fact]
    public async Task Clean_edit_with_only_rejected_uploads_is_missing_with_the_reason()
    {
        var provider = Provider(search: Answer(ThreeEditions), download: WritesAudio);

        var result = await provider.DownloadBetterAsync(
            Request(), CleanEdit(AudioCodecTier.Lossy, (_, _) => Task.FromResult<string?>("also clean")), CancellationToken.None);

        Assert.True(result.NotFound);
        Assert.Equal("also clean", result.Error);
        Assert.Equal(1 + YtDlpDownloadProvider.MaxExplicitAttempts, Calls().Length);
    }

    [Theory]
    [InlineData("echo 'ERROR: Sign in to confirm you are not a bot' >&2; exit 1", WritesAudio)]
    [InlineData(null, "echo 'ERROR: Sign in to confirm you are not a bot' >&2; exit 1")]
    public async Task Clean_edit_is_offered_again_soon_when_youtube_blocks_the_server(string? search, string download)
    {
        var provider = Provider(search ?? Answer(ThreeEditions), download);

        var result = await provider.DownloadBetterAsync(
            Request(), CleanEdit(AudioCodecTier.Lossy, (_, _) => Task.FromResult<string?>(null)), CancellationToken.None);

        Assert.True(result.Unavailable);
    }

    [Fact]
    public async Task Clean_edit_check_that_cannot_run_is_not_blamed_on_youtube()
    {
        var provider = Provider(search: Answer(ThreeEditions), download: WritesAudio);

        await Assert.ThrowsAsync<ExplicitCheckUnavailableException>(() => provider.DownloadBetterAsync(
            Request(), CleanEdit(AudioCodecTier.Lossy, (_, _) => throw new ExplicitCheckUnavailableException("down")),
            CancellationToken.None));
    }

    [Fact]
    public void Only_a_lossy_clean_edit_can_be_replaced()
    {
        var provider = Provider(search: "exit 1", download: "exit 1");

        Assert.True(provider.CanUpgrade(UpgradeFloor.ForCleanEdit(".mp3")));
        Assert.False(provider.CanUpgrade(UpgradeFloor.ForCleanEdit(".flac")));
        Assert.False(provider.CanUpgrade(new UpgradeFloor(AudioCodecTier.Lossy, 0)));
    }

    private static bool TryReadPid(string path, out int pid)
    {
        pid = 0;
        if (!File.Exists(path))
            return false;
        try
        {
            return int.TryParse(File.ReadAllText(path).Trim(), out pid) && pid > 0;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private sealed class FixedCookieJar(string cookiePath) : IYtDlpCookieJar
    {
        public Task<YtDlpCookieLease?> AcquireAsync(CancellationToken ct) =>
            Task.FromResult<YtDlpCookieLease?>(new YtDlpCookieLease(cookiePath, _ => Task.CompletedTask));
        public Task<CookieSnapshot> GetSnapshotAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SaveUploadedAsync(IReadOnlyList<YtCookie> cookies, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> DeleteUploadedAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class NoOperatorCookies : IYtDlpCookieJar
    {
        public Task<YtDlpCookieLease?> AcquireAsync(CancellationToken ct) => throw new InvalidOperationException();
        public Task<CookieSnapshot> GetSnapshotAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SaveUploadedAsync(IReadOnlyList<YtCookie> cookies, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> DeleteUploadedAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    private const string WritesAudio = """
        printf 'x' > "$stem.opus"
        echo "${target##*=}"
        """;

    private static string Answer(string json) => $"cat <<'JSON'\n{json}\nJSON";

    private DownloadRequest Request() => new("Kid Cudi", "Make Her Say", null, null, 216_000, DownloadDir);

    private string[] Calls() => File.Exists(CallLog) ? File.ReadAllLines(CallLog) : [];

    /// <summary>
    /// A provider whose yt-dlp runs <paramref name="search"/> for a flat search and otherwise
    /// <paramref name="download"/>, with <c>$args</c> (the full argument string), <c>$stem</c>
    /// (the <c>-o</c> template without <c>.%(ext)s</c>), and <c>$target</c> (the last argument) set.
    /// </summary>
    private YtDlpDownloadProvider Provider(
        string search,
        string download,
        IYtDlpCookieJar? cookieJar = null,
        string? extraArgs = null,
        int downloadSleepSeconds = 0,
        int downloadMaxSleepSeconds = 0)
    {
        var script = Path.Combine(tempDir, "yt-dlp");
        File.WriteAllText(script, $$"""
            #!/bin/sh
            args="$*"
            echo "$args" >> '{{CallLog}}'
            case " $args " in
              *" --flat-playlist "*)
            {{search}}
                exit 0
                ;;
            esac
            for arg; do target="$arg"; done
            while [ $# -gt 0 ]; do
              if [ "$1" = "-o" ]; then out="$2"; shift; fi
              shift
            done
            stem="${out%".%(ext)s"}"
            {{download}}
            """);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        return new YtDlpDownloadProvider(
            new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions
            {
                SourceDirectory = "/source",
                DestinationDirectory = "/dest",
                YtDlpPath = script,
                EnableWishlistDownloads = true,
                DownloadSleepSeconds = downloadSleepSeconds,
                DownloadMaxSleepSeconds = downloadMaxSleepSeconds,
                YtDlpExtraArgs = extraArgs ?? string.Empty,
            }),
            cookieJar ?? new NoCookieJar(),
            NullLogger<YtDlpDownloadProvider>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { }
    }
}
