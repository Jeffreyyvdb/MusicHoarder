using MusicHoarder.Api.Download;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>
/// Unit tests for the pure helpers in <see cref="YtDlpDownloadProvider"/> — no real yt-dlp binary
/// is invoked. These pin behaviors that are easy to regress: thumbnail-only output filtering,
/// extra-arg splitting, and flag-injection-safe query construction.
/// </summary>
public class YtDlpDownloadProviderTests
{
    [Theory]
    [InlineData(".webp")]
    [InlineData(".jpg")]
    [InlineData(".jpeg")]
    [InlineData(".png")]
    public void LocateProducedFile_ReturnsNull_ForThumbnailOnlyOutput(string ext)
    {
        // Regression for commit 6b277fa: a thumbnail-only result must NOT be reported as the
        // downloaded file (it would mark the item Downloaded pointing at an image the scanner ignores).
        var dir = NewTempDir();
        var stem = "thumbonly";
        File.WriteAllText(Path.Combine(dir, stem + ext), "thumb");

        Assert.Null(YtDlpDownloadProvider.LocateProducedFile(dir, stem));
    }

    [Fact]
    public void LocateProducedFile_IgnoresIntermediatePartFiles()
    {
        var dir = NewTempDir();
        var stem = "partial";
        File.WriteAllText(Path.Combine(dir, stem + ".opus.part"), "partial");

        Assert.Null(YtDlpDownloadProvider.LocateProducedFile(dir, stem));
    }

    [Fact]
    public void SplitArgs_KeepsQuotedSegmentsWhole()
    {
        var args = YtDlpDownloadProvider.SplitArgs("--proxy \"http://user:pass@host with space\"").ToArray();
        Assert.Equal(new[] { "--proxy", "http://user:pass@host with space" }, args);
    }

    [Fact]
    public void BuildSearchQuery_UsesTitleOnly_WhenArtistBlank()
    {
        var req = new DownloadRequest("", "Some Song", null, null, 1000, "/tmp");
        Assert.Equal("ytsearch10:Some Song", YtDlpSearch.BuildQuery(req));
    }

    private static MusicVideoDownloader.SearchCandidate Hit(string id, string title) => new(id, title, "Kid Cudi", 200);

    private static readonly DownloadRequest MakeHerSay =
        new("Kid Cudi", "Make Her Say", null, null, 200_000, "/tmp");

    [Fact]
    public void PickCandidate_RejectsABareCleanUpload_ButAcceptsATitleThatIsAboutBeingClean()
    {
        var (bare, _) = YtDlpSearch.Pick([Hit("a", "Make Her Say CLEAN"), Hit("b", "Make Her Say")], MakeHerSay);
        Assert.Equal("b", bare?.Id);

        var outkast = new DownloadRequest("OutKast", "So Fresh, So Clean", null, null, 200_000, "/tmp");
        var (picked, _) = YtDlpSearch.Pick([Hit("c", "OutKast - So Fresh, So Clean")], outkast);
        Assert.Equal("c", picked?.Id);
    }

    [Fact]
    public void FormatChain_FallsBackToAMuxedStream_ButNeverToAnImage()
    {
        // The chain has to survive a day when YouTube offers this server no audio-only formats:
        // "bestaudio" alone means audio-ONLY and hard-fails there. The muxed rungs need
        // [acodec!=none] so the last resort can't select a storyboard/image "format".
        Assert.StartsWith("bestaudio[ext=webm]/bestaudio/", YtDlpDownloadProvider.FormatChain);
        foreach (var rung in YtDlpDownloadProvider.FormatChain.Split('/').Where(r => r.StartsWith("best*")))
            Assert.Contains("[acodec!=none]", rung);
        Assert.EndsWith("best*[acodec!=none]", YtDlpDownloadProvider.FormatChain);
    }

    [Theory]
    [InlineData("ERROR: Unable to download webpage", false)]
    [InlineData("no results found", true)]
    [InlineData("ERROR: unable to download video data: HTTP Error 403: Forbidden", false)]
    public void LooksLikeNoResults_ClassifiesTransientFailuresVsEmpty(string stderr, bool expected)
    {
        Assert.Equal(expected, YtDlpDownloadProvider.LooksLikeNoResults(stderr));
    }

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mh-ytdlp-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}
