using MusicHoarder.Api.Download;
using SearchCandidate = MusicHoarder.Api.Download.MusicVideoDownloader.SearchCandidate;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>
/// Which YouTube hit is downloaded for a track. The listings are what YouTube answered for songs that
/// were reported as wrong downloads.
/// </summary>
public class YtDlpSearchPickTests
{
    [Fact]
    public void Takes_the_song_below_other_videos_that_share_its_words()
    {
        var (picked, skipped) = YtDlpSearch.Pick(
        [
            new("r6faEhaYHLY", "Samurai Jack Intro", "RebelToonz", 79),
            new("R7m5Int1hAA", "Captain Jack Sparrow's intro", "drakenliger", 109),
            new("Ys_PVEUqL8E", "Intro", "Jack", 168),
        ], Request("Jack", "Intro", 167_297));

        Assert.Equal("Ys_PVEUqL8E", picked?.Id);
        Assert.All(skipped, s => Assert.Equal(YtDlpRejection.OtherLength, s.Reason));
    }

    [Fact]
    public void Takes_the_next_upload_when_the_first_was_reported()
    {
        var (picked, skipped) = YtDlpSearch.Pick(
        [
            new("wrong", "Jack - Intro", "Jack", 167),
            new("right", "Jack - Intro", "Jack", 168),
        ], Request("Jack", "Intro", 167_297) with { RejectedSourceIds = new HashSet<string> { "wrong" } });

        Assert.Equal("right", picked?.Id);
        Assert.Equal(YtDlpRejection.Reported, Assert.Single(skipped).Reason);
    }

    [Fact]
    public void Takes_the_upload_as_long_as_the_song_over_the_music_video_above_it()
    {
        var (picked, _) = YtDlpSearch.Pick(
        [
            new("BjmeXRtEhqA", "DaBaby, YoungBoy Never Broke Again - BESTIE", "DaBaby", 280),
            new("l9SmrgeMnNo", "DaBaby & NBA YoungBoy - BESTIE [Official Audio]", "DaBaby", 113),
        ], Request("DaBaby, YoungBoy Never Broke Again", "Bestie", 111_970));

        Assert.Equal("l9SmrgeMnNo", picked?.Id);
    }

    [Fact]
    public void Takes_nothing_when_no_hit_is_the_song_even_at_the_right_length()
    {
        var (picked, skipped) = YtDlpSearch.Pick(
        [
            new("SwcWybDegw8", "Little Girl Wins School Fight | Homefront (2013) | Movie Clip 4K", "VVS Films", 105),
            new("cX24KlL8klY", "bando (prod.ta2cute x yugen)", "ta2cute and YUGEN", 186),
        ], Request("Cry, VVS", "Highschool", 104_150));

        Assert.Null(picked);
        Assert.All(skipped, s => Assert.Equal(YtDlpRejection.OtherSong, s.Reason));
    }

    [Theory]
    [InlineData("Kodak Black - ZEZE (feat. Travis Scott & Offset) [Instrumental]")]
    [InlineData("Kodak Black - ZEZE (Karaoke Version)")]
    [InlineData("Kodak Black - ZEZE (Remix)")]
    [InlineData("Kodak Black - ZEZE (Slowed + Reverb)")]
    [InlineData("Kodak Black - ZEZE (432Hz)")]
    [InlineData("Kodak Black - ZEZE REACTION")]
    public void Another_version_does_not_win_on_length(string otherVersion)
    {
        SearchCandidate[] hits =
        [
            new("version", otherVersion, "DRACOOOO", 228),
            new("video", "Kodak Black - ZEZE [Official Music Video]", "Kodak Black", 277),
        ];

        Assert.Equal("video", YtDlpSearch.Pick(hits, Request("Kodak Black", "ZEZE", 228_000)).Picked?.Id);
        Assert.Null(YtDlpSearch.Pick(hits[..1], Request("Kodak Black", "ZEZE", 228_000)).Picked);
    }

    [Fact]
    public void A_version_that_was_asked_for_is_taken()
    {
        SearchCandidate[] hits = [new("live", "Nirvana - Lithium (Live)", "Nirvana", 250)];

        Assert.Equal("live", YtDlpSearch.Pick(hits, Request("Nirvana", "Lithium (Live)", 250_000)).Picked?.Id);
        Assert.Equal("live", YtDlpSearch.Pick(hits, Request("Nirvana", "Lithium", 250_000, "Live at Reading")).Picked?.Id);
        Assert.Null(YtDlpSearch.Pick(hits, Request("Nirvana", "Lithium", 250_000)).Picked);
    }

    [Theory]
    [InlineData(180, 260, true)] // a music video with an intro and an outro
    [InlineData(180, 300, false)]
    [InlineData(180, 170, true)]
    [InlineData(180, 100, false)]
    [InlineData(20, 100, false)] // a skit is not answered with a full song
    public void Without_a_hit_of_the_right_length_only_a_near_one_is_taken(int songSeconds, int videoSeconds, bool taken)
    {
        var (picked, _) = YtDlpSearch.Pick(
            [new("v", "Artist - Song", "Artist", videoSeconds)], Request("Artist", "Song", songSeconds * 1000));

        Assert.Equal(taken, picked is not null);
    }

    [Fact]
    public void Without_a_requested_length_youtubes_order_decides()
    {
        var (picked, _) = YtDlpSearch.Pick(
            [new("first", "Artist - Song", "Artist", 900), new("second", "Artist - Song", "Artist", 200)], Request("Artist", "Song", 0));

        Assert.Equal("first", picked?.Id);
    }

    private static DownloadRequest Request(string artist, string title, int durationMs, string? album = null) =>
        new(artist, title, album, null, durationMs, "/tmp/unused");
}
