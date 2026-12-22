using MusicHoarder.Api.Download;

namespace MusicHoarder.Api.Tests.Download;

public class MusicVideoDownloaderTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ", "https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://music.youtube.com/watch?v=dQw4w9WgXcQ&si=abc", "https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("dQw4w9WgXcQ", "https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    public void CanonicalizePin_AcceptsUrlsAndBareIds(string input, string expected)
    {
        Assert.Equal(expected, MusicVideoDownloader.CanonicalizePin(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a video / id")]
    public void CanonicalizePin_RejectsUnusableInput(string? input)
    {
        Assert.Null(MusicVideoDownloader.CanonicalizePin(input));
    }

    [Theory]
    [InlineData(
        "BabyChiefDoit",
        "Lyrical Lemonade, BabyChiefDoit - Riley N Lamilton (Lunchbreak Freestyle) [Official Audio]",
        "BabyChiefDoit Riley N Lamilton (Lunchbreak Freestyle)")]
    [InlineData("Artist", "Song Name (Official Video) (4K)", "Artist Song Name")]
    [InlineData("Artist", "Song Name (Acoustic Session)", "Artist Song Name (Acoustic Session)")]
    [InlineData("Daft Punk", "Around the World", "Daft Punk Around the World")]
    [InlineData("", "Around the World", "Around the World")]
    [InlineData("Artist", "Other Band - Song Name", "Artist Other Band - Song Name")] // prefix ≠ artist: kept
    public void BuildSearchTerms_StripsUploadNoiseAndCreditPrefix(string artist, string title, string expected)
    {
        Assert.Equal(expected, MusicVideoDownloader.BuildSearchTerms(artist, title));
    }

    [Fact]
    public void BuildSearchTerms_AllNoiseTitle_FallsBackToRawTitle()
    {
        Assert.Equal("Artist [Official Audio]", MusicVideoDownloader.BuildSearchTerms("Artist", "[Official Audio]"));
    }

    [Theory]
    [InlineData("babychiefdoit", "Lyrical Lemonade, BabyChiefDoit - Riley", "babychiefdoit Riley")] // artist matched ignoring case
    [InlineData("Artist", "Artist - Song - Remix", "Artist Song - Remix")] // only the first spaced dash ends the credit
    [InlineData("Artist", "Artist-Song", "Artist Artist-Song")] // an unspaced dash is no credit
    public void BuildSearchTerms_DropsOnlyACreditPrefixThatNamesTheArtist(string artist, string title, string expected)
    {
        Assert.Equal(expected, MusicVideoDownloader.BuildSearchTerms(artist, title));
    }

    [Fact]
    public void BuildFormat_CapsHeightAndPrefersMp4()
    {
        Assert.Equal(
            "bestvideo[height<=?1080][ext=mp4]+bestaudio[ext=m4a]/best[height<=?1080][ext=mp4]/best",
            MusicVideoDownloader.BuildFormat(1080));
    }

    [Theory]
    [InlineData("Gbnga 2026", "https://www.youtube.com/results?search_query=Gbnga%202026")]
    [InlineData("Artist Song (Live at Wembley)", "https://www.youtube.com/results?search_query=Artist%20Song%20%28Live%20at%20Wembley%29")]
    [InlineData("A&B Song", "https://www.youtube.com/results?search_query=A%26B%20Song")]
    public void BuildSearchUrl_UsesTheUnfilteredResultsPage(string terms, string expected)
    {
        // Regression: yt-dlp's `ytsearch:` prefix sends YouTube's "Type → Video" filter, whose
        // ranking dropped GBNGA "2026" out of the top 20 while the results page had it at rank 1.
        var url = MusicVideoDownloader.BuildSearchUrl(terms);

        Assert.Equal(expected, url);
        Assert.DoesNotContain("ytsearch", url);
        Assert.DoesNotContain("official", url); // no "official video" suffix baked into the query
    }

    [Fact]
    public void ParseFlatSearch_SkipsChannelsMixesAndPlaylists()
    {
        // The unfiltered results page interleaves non-video rows between the videos.
        const string json = """
        {"entries":[
          {"_type":"url","ie_key":"YoutubeTab","id":"UCP5JdQMz8A2cebNmrnJeatA","title":"GBNGA"},
          {"_type":"url","ie_key":"Youtube","id":"HC03NpSvxQM","title":"2026","channel":"GBNGA","duration":122.0},
          {"_type":"url","ie_key":"YoutubeTab","id":"RDHC03NpSvxQM","title":"Mix - 2026"},
          {"_type":"playlist","id":"PLDLhza1SM6QRai","title":"GBNGA"}
        ]}
        """;

        var parsed = MusicVideoDownloader.ParseFlatSearch(json);

        Assert.Equal(["HC03NpSvxQM"], parsed.Select(c => c.Id).ToArray());
    }

    [Fact]
    public void ParseFlatSearch_ReadsEntries_ToleratingMissingFields()
    {
        const string json = """
        {"entries":[
          {"id":"abc123","title":"Song (Official Video)","channel":"Artist","duration":231.5},
          {"id":"def456","title":"Song (Official Audio)","uploader":"Artist - Topic"},
          {"title":"no id — skipped"},
          {"id":"ghi789"}
        ]}
        """;

        var parsed = MusicVideoDownloader.ParseFlatSearch(json);

        Assert.Equal(3, parsed.Count);
        Assert.Equal(new MusicVideoDownloader.SearchCandidate("abc123", "Song (Official Video)", "Artist", 231.5), parsed[0]);
        Assert.Equal("Artist - Topic", parsed[1].Channel); // uploader fallback
        Assert.Null(parsed[1].DurationSeconds);
        Assert.Equal("", parsed[2].Title);
    }

    [Theory]
    [InlineData(""","channel_is_verified":true""", true)]
    [InlineData(""","channel_is_verified":null""", false)]
    [InlineData("", false)]
    public void ParseFlatSearch_ReadsTheChannelsBadge(string field, bool verified)
    {
        var parsed = MusicVideoDownloader.ParseFlatSearch(
            """{"entries":[{"id":"abc123","title":"Drake - Hotline Bling","channel":"Drake"FIELD}]}""".Replace("FIELD", field));

        Assert.Equal(verified, Assert.Single(parsed).ChannelVerified);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"no\":\"entries\"}")]
    public void ParseFlatSearch_UnusableJson_ReturnsEmpty(string json)
    {
        Assert.Empty(MusicVideoDownloader.ParseFlatSearch(json));
    }

    [Theory]
    [InlineData("dQw4w9WgXcQ\n212\n", "dQw4w9WgXcQ", 212)]
    [InlineData("dQw4w9WgXcQ\n212.7\n", "dQw4w9WgXcQ", 213)]
    [InlineData("dQw4w9WgXcQ\nNA\n", "dQw4w9WgXcQ", null)]
    [InlineData("dQw4w9WgXcQ\n", "dQw4w9WgXcQ", null)]
    [InlineData("", null, null)]
    public void ParsePrinted_ReadsIdAndDuration(string stdout, string? expectedId, int? expectedDuration)
    {
        var (id, duration) = MusicVideoDownloader.ParsePrinted(stdout);
        Assert.Equal(expectedId, id);
        Assert.Equal(expectedDuration, duration);
    }
}
