using MusicHoarder.Api.Download;

namespace MusicHoarder.Api.Tests.Download;

public class MusicVideoCandidateRankerTests
{
    [Theory]
    [InlineData("Song (Official Video) [4K]", "Song")]
    [InlineData("Song (HD) (Explicit)", "Song")]
    [InlineData("Song (Lunchbreak Freestyle)", "Song (Lunchbreak Freestyle)")]
    [InlineData("Song (Mahdi)", "Song (Mahdi)")] // "hd" counts only as a whole word
    public void StripNoiseSegments_RemovesUploadNoiseButKeepsSubtitles(string title, string expected)
    {
        Assert.Equal(expected, MusicVideoCandidateRanker.StripNoiseSegments(title));
    }

    [Theory]
    [InlineData("BabyChiefDoit", "Lyrical Lemonade, BabyChiefDoit - Riley [Official Audio]", "Riley")]
    [InlineData("babychiefdoit", "Lyrical Lemonade, BabyChiefDoit - Riley", "Riley")] // artist matched ignoring case
    [InlineData("Artist", "Other Band - Song", "Other Band - Song")] // prefix does not name the artist
    [InlineData("", "Other Band - Song", "Other Band - Song")] // no artist to look for
    [InlineData("Artist", "Artist - Song - Remix", "Song - Remix")] // only the first spaced dash ends the credit
    [InlineData("Artist", "Artist -  Song", " Song")] // not trimmed: callers trim or tokenize
    public void StripNoiseAndCreditPrefix_LeavesTheSongsOwnTitle(string artist, string title, string expected)
    {
        Assert.Equal(expected, MusicVideoCandidateRanker.StripNoiseAndCreditPrefix(artist, title));
    }

    [Theory]
    [InlineData("Song Name (Official Audio)", "Some Channel", true)]
    [InlineData("Song Name [Audio]", "Some Channel", true)]
    [InlineData("Song Name (Lyrics)", "Some Channel", true)]
    [InlineData("Song Name — Visualizer", "Some Channel", true)]
    [InlineData("Song Name", "Artist - Topic", true)]
    [InlineData("Song Name (Official Video)", "Artist", false)]
    [InlineData("Song Name (Official Music Video)", "Lyrical Lemonade", false)]
    [InlineData("Song Name", "Artist", false)]
    public void LooksLikeAudioOnlyUpload_ClassifiesUploads(string title, string channel, bool expected)
    {
        Assert.Equal(expected, MusicVideoCandidateRanker.LooksLikeAudioOnlyUpload(title, channel));
    }

    private static IReadOnlyCollection<string> Tokens(string artist, string title) =>
        MusicVideoCandidateRanker.TitleTokens(artist, title);

    private static MusicVideoCandidateRanker.SongTarget Target(string artist, string title) =>
        MusicVideoCandidateRanker.SongTarget.For(artist, title);

    [Fact]
    public void RankCandidates_PrefersOfficialVideoOverOfficialAudio()
    {
        // The search order mimics YouTube relevance: the audio upload ranks first (it's the popular
        // one), but the scorer must still pick the actual music video.
        var candidates = new List<MusicVideoDownloader.SearchCandidate>
        {
            new("aud", "BabyChiefDoit - Riley N Lamilton (Lunchbreak Freestyle) [Official Audio]", "Lyrical Lemonade", 212),
            new("vid", "BabyChiefDoit - Riley N Lamilton (Lunchbreak Freestyle) [Official Video]", "Lyrical Lemonade", 231),
            new("lyr", "BabyChiefDoit - Riley N Lamilton - Lyrics", "LyricsHub", 212),
        };
        var target = Target("BabyChiefDoit", "Riley N Lamilton (Lunchbreak Freestyle)");

        Assert.Equal("vid", MusicVideoCandidateRanker.RankCandidates(candidates, 212_000, target).FirstOrDefault()?.Id);
    }

    [Fact]
    public void RankCandidates_RejectsWrongSongOfficialVideo()
    {
        // Regression: the artist's unrelated official video must NOT win just because it is a real
        // video — with only wrong-song and audio-only options, nothing qualifies.
        var candidates = new List<MusicVideoDownloader.SearchCandidate>
        {
            new("aud", "Lyrical Lemonade, BabyChiefDoit - Riley N Lamilton (Lunchbreak Freestyle) [Official Audio]", "Lyrical Lemonade", 145),
            new("wrong", "BabyChiefDoit - WENT WEST (Official Music Video)", "Lyrical Lemonade", 163),
        };
        var target = Target(
            "BabyChiefDoit", "Lyrical Lemonade, BabyChiefDoit - Riley N Lamilton (Lunchbreak Freestyle) [Official Audio]");

        Assert.Null(MusicVideoCandidateRanker.RankCandidates(candidates, 145_000, target).FirstOrDefault());
    }

    [Fact]
    public void RankCandidates_PenalizesTopicChannelsAndWrongDurations()
    {
        var candidates = new List<MusicVideoDownloader.SearchCandidate>
        {
            new("topic", "Song Name", "Artist - Topic", 212),
            new("sped", "Song Name (sped up)", "NightcoreHub", 150),
            new("plain", "Song Name", "Artist", 220),
        };
        Assert.Equal("plain",
            MusicVideoCandidateRanker.RankCandidates(candidates, 212_000, Target("Artist", "Song Name")).FirstOrDefault()?.Id);
    }

    [Fact]
    public void RankCandidates_TieBreaksBySearchOrder()
    {
        var candidates = new List<MusicVideoDownloader.SearchCandidate>
        {
            new("first", "Song (Official Video)", "Artist", 212),
            new("second", "Song (Official Video)", "Artist", 213),
        };

        Assert.Equal("first",
            MusicVideoCandidateRanker.RankCandidates(candidates, 212_000, Target("Artist", "Song")).FirstOrDefault()?.Id);
    }

    [Fact]
    public void RankCandidates_EmptyList_ReturnsEmpty()
    {
        Assert.Null(MusicVideoCandidateRanker.RankCandidates([], 200_000, Target("Artist", "Song")).FirstOrDefault());
    }

    [Theory]
    [InlineData("Song Name (Live at Wembley)", true)]
    [InlineData("Song Name cover by somebody", true)]
    [InlineData("Alive Song Name (Official Video)", false)]
    [InlineData("Song Name Discovery", false)]
    public void ScoreCandidate_PenalizesLiveAndCovers_ButNotSubstrings(string title, bool penalized)
    {
        var target = Target("Artist", "Song Name");
        var candidate = new MusicVideoDownloader.SearchCandidate("x", title, "Artist", 212);
        var baseline = new MusicVideoDownloader.SearchCandidate("y", "Song Name", "Artist", 212);
        var delta = MusicVideoCandidateRanker.ScoreCandidate(candidate, 212_000, target)
            - MusicVideoCandidateRanker.ScoreCandidate(baseline, 212_000, target);
        // The official-video variants gain a bonus; the point is they are not penalized.
        Assert.Equal(penalized, delta < 0);
    }

    [Fact]
    public void ScoreCandidate_DurationNearSong_ScoresAboveWildMismatch()
    {
        var target = Target("Artist", "Song");
        var near = new MusicVideoDownloader.SearchCandidate("a", "Song", "Artist", 225);
        var wild = new MusicVideoDownloader.SearchCandidate("b", "Song", "Artist", 700);

        Assert.True(
            MusicVideoCandidateRanker.ScoreCandidate(near, 212_000, target)
                > MusicVideoCandidateRanker.ScoreCandidate(wild, 212_000, target));
    }

    [Theory]
    [InlineData(185, 15)] // 15 s shorter: the same recording
    [InlineData(290, 15)] // 90 s longer: an intro and an outro
    [InlineData(184, 0)]
    [InlineData(291, 0)]
    [InlineData(100, 0)] // half the song is not yet a wild mismatch
    [InlineData(99, -25)]
    [InlineData(500, 0)] // nor is two and a half times it
    [InlineData(501, -25)]
    public void ScoreCandidate_DurationWindowBoundaries(int videoSeconds, int expectedDelta)
    {
        var target = Target("Artist", "Song");
        var timed = new MusicVideoDownloader.SearchCandidate("a", "Song", "Artist", videoSeconds);
        var untimed = new MusicVideoDownloader.SearchCandidate("b", "Song", "Artist", null);

        Assert.Equal(
            expectedDelta,
            MusicVideoCandidateRanker.ScoreCandidate(timed, 200_000, target)
                - MusicVideoCandidateRanker.ScoreCandidate(untimed, 200_000, target));
    }

    [Fact]
    public void RankCandidates_KeepsACandidateScoringExactlyZero()
    {
        // +30 title, +20 "music video", -50 audio-only marker.
        var target = Target("Artist", "Song");
        var candidate = new MusicVideoDownloader.SearchCandidate(
            "x", "Artist - Song (Music Video) (Official Audio)", "Artist", null);

        Assert.Equal(0, MusicVideoCandidateRanker.ScoreCandidate(candidate, null, target));
        Assert.Single(MusicVideoCandidateRanker.RankCandidates([candidate], null, target));
    }

    // Production, 2026-11-24: a same-title song by someone else took full title credit, the
    // official-video bonus and the length bonus, and won the ranking.
    [Theory]
    [InlineData("Yung Miami", "Blink Twice", "Rose Gray - Blink Twice (Official Video)", "Rose Gray")]
    [InlineData("Offset", "Trickin'", "DDG - Trickin' [Official Video]", "DDG")]
    [InlineData("Westside Gunn", "DON PISTOLA", "Guelo Star - Don Pistola (Official Video)", "MusicFireVEVO")]
    [InlineData("Gucci Mane", "Get the F Out My Face",
        "Rich Homie Quan - Get TF Out My Face ft. Young Thug (Official Video)", "RichHomieQuanVEVO")]
    [InlineData("Offset", "Pop Shit", "Gunna - pop it [Official Video]", "Gunna")]
    [InlineData("Offset", "5 Star", "Wiz Khalifa - 5 Star (feat. Gunna) [Official Music Video]", "Wiz Khalifa")]
    [InlineData("Jack Harlow", "PRESSURE", "mgk - PRESSURE (Official Music Video)", "mgk")]
    public void RankCandidates_DropsAnotherArtistsSongOfTheSameTitle(
        string artist, string title, string videoTitle, string channel)
    {
        var wrong = new MusicVideoDownloader.SearchCandidate("wrong", videoTitle, channel, 200);

        Assert.True(MusicVideoCandidateRanker.ScoreCandidate(wrong, 200_000, Target(artist, title)) < 0);
        Assert.Empty(MusicVideoCandidateRanker.RankCandidates([wrong], 200_000, Target(artist, title)));
    }

    [Fact]
    public void RankCandidates_PrefersTheArtistsVideoOverAnotherArtistsSameTitle()
    {
        // The wrong one ranks first on YouTube and is the "better" upload by every other signal.
        var candidates = new List<MusicVideoDownloader.SearchCandidate>
        {
            new("ddg", "DDG - Trickin' [Official Video]", "DDG", 200),
            new("offset", "Offset - Trickin' (Visual)", "OffsetVEVO", 260),
        };

        Assert.Equal("offset",
            MusicVideoCandidateRanker.RankCandidates(candidates, 200_000, Target("Offset", "Trickin'")).FirstOrDefault()?.Id);
    }

    // The common case, which must keep its full score: the artist named in the title (however it is
    // punctuated or joined to the song title), in the channel, or as a featured guest.
    [Theory]
    [InlineData("Belly Gang Kushington", "No Jewelry",
        "Belly Gang Kushington - No Jewelry (Official Music Video)", "Belly Gang Kushington")]
    [InlineData("Pooh Shiesty", "Last Man Breathin",
        "Pooh Shiesty- Last Man Breathing(Official Video)#308xmc#poohshiesty", "308XMC")]
    [InlineData("Casanova", "Set Trippin",
        "Casanova \"Set Trippin\" (WSHH Exclusive - Official Music Video)", "WORLDSTARHIPHOP")]
    [InlineData("Offset, Don Toliver", "Every Night",
        "Offset ft. Don Toliver – Every Night (Official Music Video)", "Midnight Rap")]
    [InlineData("Gucci Mane", "All I Have", "BIG30 ft. Gucci Mane - All I Have [Official Video]", "BIG30")]
    [InlineData("Clipse, Pusha T & Malice", "The Birds Don't Sing",
        "Clipse, John Legend, Voices of Fire - The Birds Don't Sing (Official Video)", "Clipse")]
    [InlineData("Malice", "The Birds Don't Sing", "The Birds Don't Sing (Official Video)", "Clipse, Pusha T & Malice")]
    [InlineData("A$AP Rocky", "Praise The Lord (Da Shine)",
        "A$AP Rocky - Praise The Lord (Da Shine) (Official Video) ft. Skepta", "ASAPROCKYUPTOWN")]
    [InlineData("A$AP Rocky", "Praise The Lord (Da Shine)",
        "Praise The Lord (Da Shine) (Official Video)", "AsapRockyVEVO")]
    [InlineData("Yeat", "Gët Busy", "Yëat - Gët Busy (Official Video)", "Lyrical Lemonade")]
    [InlineData("Tay-K", "The Race", "Tay-K - The Race (Official Video)", "Tay-K")]
    [InlineData("Tay-K", "The Race", "Tay K - The Race (Official Video)", "WORLDSTARHIPHOP")]
    [InlineData("J. Cole", "Middle Child", "J.Cole - Middle Child (Official Video)", "Dreamville")]
    [InlineData("Drake", "Hotline Bling", "Drake-Hotline Bling (Official Video)", "OVO Sound")]
    [InlineData("Pooh Shiesty", "Last Man Breathin", "Last Man Breathing - Pooh Shiesty(Official Video)", "308XMC")]
    [InlineData("YOASOBI", "アイドル", "YOASOBI「アイドル」 Official Music Video", "Sony Music (Japan)")]
    [InlineData("Drake", "Hotline Bling", "Hotline Bling (Official Video)", "Drake_Official")]
    [InlineData("Official Hige Dandism", "Pretender", "Pretender (Official Video)", "Official Hige Dandism")]
    [InlineData("NAV", "Myself", "Myself (Official Music Video)", "NAV - Official")]
    [InlineData("Juice WRLD", "Lucid Dreams", "Lucid Dreams (Official Music Video)", "JuiceWRLDVEVO")]
    public void ScoreCandidate_TheArtistsOwnVideo_KeepsItsFullScore(
        string artist, string title, string videoTitle, string channel)
    {
        var right = new MusicVideoDownloader.SearchCandidate("right", videoTitle, channel, 200);

        Assert.Equal(75, MusicVideoCandidateRanker.ScoreCandidate(right, 200_000, Target(artist, title)));
    }

    // Real search rows, 2026-12-22: the artist's own upload without the words "official video".
    [Theory]
    [InlineData("Kendrick Lamar", "HUMBLE.", "Kendrick Lamar - HUMBLE.", "Kendrick Lamar")]
    [InlineData("Drake", "Hotline Bling", "Drake - Hotline Bling", "Drake")]
    [InlineData("GBNGA", "2026", "GBNGA - 2026", "GBNGA")]
    [InlineData("Westside Gunn", "DON PISTOLA", "DON PISTOLA", "WestsideGunn")] // written run-together
    [InlineData("Playboi Carti", "Magnolia", "Playboi Carti - Magnolia (Explicit) [4K]", "PlayboiCartiVEVO")]
    [InlineData("A$AP Rocky", "Praise The Lord (Da Shine)", "A$AP Rocky - Praise The Lord (Da Shine) ft. Skepta", "A$AP Rocky")]
    [InlineData("Lil Kleine & Ronnie Flex", "Drank & Drugs", "Lil Kleine & Ronnie Flex - Drank & Drugs (prod. Jack $hirak)", "Lil Kleine")]
    [InlineData("Juice WRLD", "Lucid Dreams", "Juice WRLD - Lucid Dreams (Directed by Cole Bennett)", "Juice WRLD")]
    public void ScoreCandidate_TheArtistsOwnChannel_NeedsNoOfficialVideoInTheTitle(
        string artist, string title, string videoTitle, string channel)
    {
        var own = new MusicVideoDownloader.SearchCandidate("own", videoTitle, channel, 200, ChannelVerified: true);

        Assert.Equal(75, MusicVideoCandidateRanker.ScoreCandidate(own, 200_000, Target(artist, title)));
        // The same words on a channel without YouTube's badge are what a fan would write.
        Assert.Equal(45, MusicVideoCandidateRanker.ScoreCandidate(
            own with { ChannelVerified = false }, 200_000, Target(artist, title)));
    }

    [Theory]
    // Someone else's channel, badge or not.
    [InlineData("Drake", "Hotline Bling", "Drake - Hotline Bling (Parody)", "Bart Baker", true)]
    [InlineData("Drake", "Hotline Bling", "Drake - Hotline Bling PARODY", "Drake Parodies", true)]
    [InlineData("Drake", "Hotline Bling", "Drake - Hotline Bling", "Drake & Friends", true)]
    [InlineData("Drake", "Hotline Bling", "Drake - Hotline Bling", "Drake Media", false)]
    [InlineData("Kendrick Lamar", "HUMBLE.", "HUMBLE - Kendrick Lamar (DAMN)", "Kendrick Lamar Spotlight", false)]
    [InlineData("Kendrick Lamar", "HUMBLE.", "Kendrick Lamar - HUMBLE. [Lyrics]", "Aquila", true)]
    [InlineData("Radiohead", "Lotus Flower", "Lotus Flower | Radiohead | From The Basement", "From The Basement", true)]
    // The artist's own channel, but not this song's video.
    [InlineData("Drake", "Hotline Bling", "Hotline Bling (Parody)", "Drake", true)]
    [InlineData("Kendrick Lamar", "HUMBLE.", "Kendrick Lamar - DNA./HUMBLE.", "Kendrick Lamar", true)]
    [InlineData("Kendrick Lamar", "HUMBLE.", "HUMBLE. (Behind the Scenes Video)", "Kendrick Lamar", true)]
    [InlineData("Radiohead", "Lotus Flower", "Lotus Flower (From the Basement)", "Radiohead", true)]
    [InlineData("Playboi Carti", "Magnolia", "Playboi Carti - Magnolia (Audio)", "Playboi Carti", true)]
    [InlineData("Playboi Carti", "Magnolia", "Playboi Carti - Magnolia (Remix)", "Playboi Carti", true)]
    [InlineData("Playboi Carti", "Magnolia", "Playboi Carti - Magnolia (Live at Rolling Loud)", "Playboi Carti", true)]
    [InlineData("Playboi Carti", "Magnolia", "Playboi Carti - Magnolia Lyrics", "Playboi Carti", true)]
    [InlineData("Kendrick Lamar", "LOVE.", "Kendrick Lamar - All The Love", "Kendrick Lamar", true)]
    [InlineData("Gucci Mane", "She on GO", "Gucci Mane - She Be Puttin' On", "Gucci Mane", true)]
    [InlineData("Nelcon", "Munchen", "Munchen", "Nelcon - Topic", true)]
    public void ScoreCandidate_WithoutOfficialVideo_AnythingButTheArtistsOwnVideoStaysUnderTheBar(
        string artist, string title, string videoTitle, string channel, bool verified)
    {
        var candidate = new MusicVideoDownloader.SearchCandidate("x", videoTitle, channel, 200, ChannelVerified: verified);

        Assert.True(MusicVideoCandidateRanker.ScoreCandidate(candidate, 200_000, Target(artist, title)) < 75);
    }

    [Fact]
    public void ScoreCandidate_TheArtistsOwnChannel_AddsNothingToAnOfficialVideo()
    {
        // On top of each other they would lift a half-matched title over the bar.
        var target = Target("Artist", "Money Trees");
        var official = new MusicVideoDownloader.SearchCandidate(
            "x", "Artist - Money Trees (Official Video)", "Artist", 200, ChannelVerified: true);

        Assert.Equal(75, MusicVideoCandidateRanker.ScoreCandidate(official, 200_000, target));
        Assert.Equal(60, MusicVideoCandidateRanker.ScoreCandidate(
            official with { Title = "Artist - Money (Official Video)" }, 200_000, target));
    }

    [Fact]
    public void RankCandidates_PutsTheVideoAheadOfTheChannelsOwnStillImageUpload()
    {
        var candidates = new List<MusicVideoDownloader.SearchCandidate>
        {
            new("cover", "HUMBLE.", "Kendrick Lamar", 177, ChannelVerified: true),
            new("video", "Kendrick Lamar - HUMBLE. (Official Video)", "Kendrick Lamar", 184, ChannelVerified: true),
        };

        Assert.Equal(["video", "cover"], MusicVideoCandidateRanker.RankCandidates(
            candidates, 177_000, Target("Kendrick Lamar", "HUMBLE.")).Select(c => c.Id));
    }

    [Theory]
    [InlineData("NAV", "Navigate The Night (Official Video)", "Navigation Records")] // a word, not a substring
    [InlineData("Future", "Song (Official Video)", "Futures Market")]
    [InlineData("Future", "Other Rapper - Mask Off (Official Video)", "Future Beats")] // stray word in unrelated channel
    [InlineData("UN", "Other - Song (Official Video)", "Unofficial")] // "unofficial" must not strip to "un"
    [InlineData("Gucci Mane", "Natasha - Song (Official Video)", "Gucci")] // part of a name is not the name
    public void NamesAnArtist_MatchesWholeWordsOnly(string artist, string videoTitle, string channel)
    {
        var candidate = new MusicVideoDownloader.SearchCandidate("x", videoTitle, channel, 200);

        Assert.False(MusicVideoCandidateRanker.NamesAnArtist(candidate, MusicVideoCandidateRanker.ArtistKeys(artist)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("¥$")]
    public void NamesAnArtist_NoArtistToLookFor_IsNoEvidence(string artist)
    {
        var candidate = new MusicVideoDownloader.SearchCandidate("x", "Song (Official Video)", "Someone", 200);

        Assert.Null(MusicVideoCandidateRanker.NamesAnArtist(candidate, MusicVideoCandidateRanker.ArtistKeys(artist)));
        Assert.Equal(75, MusicVideoCandidateRanker.ScoreCandidate(candidate, 200_000, Target(artist, "Song")));
    }

    [Theory]
    [InlineData("Juice WRLD", "JuiceWRLD - Lucid Dreams (Official Video)", true)]
    [InlineData("Tay-K", "TayK - The Race", true)]
    [InlineData("T I", "TI - Song", false)] // a run-together name under three letters is too ambiguous
    public void NamesAnArtist_ReadsAMultiWordNameWrittenRunTogether(string artist, string videoTitle, bool expected)
    {
        var candidate = new MusicVideoDownloader.SearchCandidate("x", videoTitle, "Some Uploader", 200);

        Assert.Equal(expected, MusicVideoCandidateRanker.NamesAnArtist(candidate, MusicVideoCandidateRanker.ArtistKeys(artist)));
    }

    [Fact]
    public void ArtistKeys_SplitsEveryJoinerOfACreditAndKeepsTheWholeName()
    {
        Assert.Equal(
            ["clipse", "clipse pusha t", "clipse pusha t malice", "malice", "pusha t"],
            MusicVideoCandidateRanker.ArtistKeys("Clipse, Pusha T & Malice").Order().ToArray());
        Assert.Equal(
            ["drake", "drake feat future", "future"],
            MusicVideoCandidateRanker.ArtistKeys("Drake feat. Future").Order().ToArray());
    }

    [Fact]
    public void TitleTokens_StripNoiseArtistAndGenericWords()
    {
        var tokens = Tokens(
            "BabyChiefDoit", "Lyrical Lemonade, BabyChiefDoit - Riley N Lamilton (Lunchbreak Freestyle) [Official Audio]");

        Assert.Equal(["freestyle", "lamilton", "lunchbreak", "n", "riley"], tokens.Order().ToArray());
        Assert.DoesNotContain("official", tokens);
        Assert.DoesNotContain("babychiefdoit", tokens);
    }

    [Theory]
    [InlineData("Gucci Mane", "She on GO", new[] { "go", "on", "she" })]
    [InlineData("Offset", "5 Star", new[] { "5", "star" })]
    [InlineData("Kendrick Lamar", "u", new[] { "u" })]
    [InlineData("Drake", "9", new[] { "9" })]
    [InlineData("21 Savage", "X", new[] { "x" })]
    [InlineData("Jay-Z", "4:44", new[] { "4", "44" })]
    [InlineData("J. Cole", "G.O.M.D.", new[] { "gomd" })]
    [InlineData("Clipse", "The Birds Don't Sing", new[] { "birds", "dont", "sing" })]
    [InlineData("Clipse", "The Birds Don´t Sing", new[] { "birds", "dont", "sing" })]
    [InlineData("Yeat", "Gët Busy", new[] { "busy", "get" })]
    [InlineData("Lil Dicky", "$ave Dat Money", new[] { "dat", "money", "save" })]
    [InlineData("Fifth Harmony", "BO$$", new[] { "boss" })]
    [InlineData("Lil Nas X", "X", new[] { "x" })]
    [InlineData("Black Sabbath", "Black Sabbath", new[] { "black", "sabbath" })]
    [InlineData("Artist", "Song ft. Guest", new[] { "guest", "song" })]
    public void TitleTokens_KeepShortWordsAndDigitsAndFoldPunctuation(string artist, string title, string[] expected)
    {
        Assert.Equal(expected, Tokens(artist, title).Order().ToArray());
    }

    [Theory]
    [InlineData("babychiefdoit", "Lyrical Lemonade, BabyChiefDoit - Riley", new[] { "riley" })] // artist matched ignoring case
    [InlineData("Artist", "Other Band - Song Name", new[] { "band", "name", "other", "song" })] // prefix does not name the artist
    [InlineData("", "Other Band - Song Name", new[] { "band", "name", "other", "song" })] // no artist to look for
    [InlineData("Artist", "Artist - Song - Remix", new[] { "remix", "song" })] // only the first spaced dash ends the credit
    public void TitleTokens_DropOnlyACreditPrefixThatNamesTheArtist(string artist, string title, string[] expected)
    {
        Assert.Equal(expected, Tokens(artist, title).Order().ToArray());
    }

    [Fact]
    public void ScoreCandidate_ShortTitleTokensDistinguishSameArtistSongs()
    {
        // Production, 2026-11-24: "She on GO" previously dropped "on" and "GO" (< 3 chars), so
        // "She Be Puttin' On" matched 1/1 on "she" and scored 75. Keeping short tokens drops it
        // below 75 while the real song still scores 75.
        var target = Target("Gucci Mane", "She on GO");
        var wrong = new MusicVideoDownloader.SearchCandidate(
            "wrong", "Gucci Mane & Waka Flocka Flame - She Be Puttin' On (Official Video)", "Gucci Mane", 200);
        var right = new MusicVideoDownloader.SearchCandidate(
            "right", "Gucci Mane - She on GO (Official Video)", "Gucci Mane", 200);

        Assert.True(MusicVideoCandidateRanker.ScoreCandidate(wrong, 200_000, target) < 75);
        Assert.Equal(75, MusicVideoCandidateRanker.ScoreCandidate(right, 200_000, target));
        Assert.Equal("right", MusicVideoCandidateRanker.RankCandidates([wrong, right], 200_000, target).FirstOrDefault()?.Id);
    }

    [Theory]
    [InlineData("Kendrick Lamar", "u", "Kendrick Lamar - HUMBLE. (Official Video)", "KendrickLamarVEVO")]
    [InlineData("Drake", "9", "Drake - 2019 Freestyle (Official Video)", "DrakeVEVO")]
    [InlineData("21 Savage", "X", "21 Savage - Bank Account Remix (Official Video)", "21 Savage")]
    [InlineData("21 Savage", "X", "21 Savage x Metro Boomin - Glock in My Lap (Official Music Video)", "21 Savage")]
    [InlineData("Drake", "4K", "Drake - Hotline Bling (Official Video) [4K]", "Drake")]
    [InlineData("Gucci Mane", "She on GO", "Gucci Mane - Gonna Be Good (Official Video)", "Gucci Mane")]
    [InlineData("Gucci Mane", "She on GO", "Gucci Mane - Put On (Official Video)", "Gucci Mane")]
    [InlineData("Drake", "In My Feelings", "Drake - In The Bible (Official Video)", "Drake")]
    [InlineData("Drake", "To the Max", "Drake - Back To Back (Official Video)", "Drake")]
    [InlineData("Juice WRLD", "By Myself", "Juice WRLD - Lucid Dreams (Directed by Cole Bennett) (Official Music Video)", "Lyrical Lemonade")]
    [InlineData("Lil Nas X", "X", "Lil Nas X - Old Town Road (Official Video)", "Lil Nas X")]
    [InlineData("Black Sabbath", "Black Sabbath", "Black Sabbath - Paranoid (Official Video)", "Black Sabbath")]
    [InlineData("Offset", "5 Star", "Offset - 50 Bars (Official Video)", "OffsetVEVO")]
    [InlineData("Artist", "Thin", "Artist - Thing (Official Video)", "Artist")]
    [InlineData("Artist", "Sin", "Artist - Sing (Official Video)", "Artist")]
    public void ScoreCandidate_ShortTitleTokensMatchWholeWordsOnly(
        string artist, string title, string wrongVideoTitle, string channel)
    {
        var wrong = new MusicVideoDownloader.SearchCandidate("wrong", wrongVideoTitle, channel, 200);

        Assert.True(MusicVideoCandidateRanker.ScoreCandidate(wrong, 200_000, Target(artist, title)) < 0);
        Assert.Empty(MusicVideoCandidateRanker.RankCandidates([wrong], 200_000, Target(artist, title)));
    }

    [Theory]
    [InlineData("Kendrick Lamar", "u", "Kendrick Lamar - u (Official Video)", "KendrickLamarVEVO")]
    [InlineData("Drake", "9", "Drake - 9 (Official Video)", "DrakeVEVO")]
    [InlineData("21 Savage", "X", "21 Savage - X ft. Future (Official Music Video)", "21 Savage")]
    [InlineData("Lil Nas X", "X", "Lil Nas X - X (Official Video)", "Lil Nas X")]
    [InlineData("Black Sabbath", "Black Sabbath", "Black Sabbath - Black Sabbath (Official Video)", "Black Sabbath")]
    [InlineData("Offset", "5 Star", "Offset - 5 Star (Official Music Video)", "OffsetVEVO")]
    [InlineData("J. Cole", "G.O.M.D.", "J. Cole - GOMD (Official Music Video)", "JColeVEVO")]
    [InlineData("Yeat", "Gët Busy", "Yeat - Get Busy (Official Video)", "Lyrical Lemonade")]
    [InlineData("Clipse", "The Birds Don't Sing", "Clipse - The Birds Dont Sing (Official Video)", "Clipse")]
    [InlineData("Fifth Harmony", "BO$$", "Fifth Harmony - Boss (Official Video)", "FifthHarmonyVEVO")]
    [InlineData("Pooh Shiesty", "Last Man Breathing", "Pooh Shiesty - Last Man Breathin (Official Video)", "308XMC")]
    public void ScoreCandidate_ShortTitlesAndNormalizedVariantsKeepFullScore(
        string artist, string title, string videoTitle, string channel)
    {
        var right = new MusicVideoDownloader.SearchCandidate("right", videoTitle, channel, 200);

        Assert.Equal(75, MusicVideoCandidateRanker.ScoreCandidate(right, 200_000, Target(artist, title)));
    }
}
