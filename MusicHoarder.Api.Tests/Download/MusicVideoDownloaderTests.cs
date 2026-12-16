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

    [Theory]
    [InlineData("Song (Official Video) [4K]", "Song")]
    [InlineData("Song (HD) (Explicit)", "Song")]
    [InlineData("Song (Lunchbreak Freestyle)", "Song (Lunchbreak Freestyle)")]
    [InlineData("Song (Mahdi)", "Song (Mahdi)")] // "hd" counts only as a whole word
    public void StripNoiseSegments_RemovesUploadNoiseButKeepsSubtitles(string title, string expected)
    {
        Assert.Equal(expected, MusicVideoDownloader.StripNoiseSegments(title));
    }

    [Fact]
    public void BuildFormat_CapsHeightAndPrefersMp4()
    {
        Assert.Equal(
            "bestvideo[height<=?1080][ext=mp4]+bestaudio[ext=m4a]/best[height<=?1080][ext=mp4]/best",
            MusicVideoDownloader.BuildFormat(1080));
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
        Assert.Equal(expected, MusicVideoDownloader.LooksLikeAudioOnlyUpload(title, channel));
    }

    private static IReadOnlyCollection<string> Tokens(string artist, string title) =>
        MusicVideoDownloader.TitleTokens(artist, title);

    private static MusicVideoDownloader.SongTarget Target(string artist, string title) =>
        MusicVideoDownloader.SongTarget.For(artist, title);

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

        Assert.Equal("vid", MusicVideoDownloader.RankCandidates(candidates, 212_000, target).FirstOrDefault()?.Id);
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

        Assert.Null(MusicVideoDownloader.RankCandidates(candidates, 145_000, target).FirstOrDefault());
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
            MusicVideoDownloader.RankCandidates(candidates, 212_000, Target("Artist", "Song Name")).FirstOrDefault()?.Id);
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
            MusicVideoDownloader.RankCandidates(candidates, 212_000, Target("Artist", "Song")).FirstOrDefault()?.Id);
    }

    [Fact]
    public void RankCandidates_EmptyList_ReturnsEmpty()
    {
        Assert.Null(MusicVideoDownloader.RankCandidates([], 200_000, Target("Artist", "Song")).FirstOrDefault());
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
        var delta = MusicVideoDownloader.ScoreCandidate(candidate, 212_000, target)
            - MusicVideoDownloader.ScoreCandidate(baseline, 212_000, target);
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
            MusicVideoDownloader.ScoreCandidate(near, 212_000, target)
                > MusicVideoDownloader.ScoreCandidate(wild, 212_000, target));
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
            MusicVideoDownloader.ScoreCandidate(timed, 200_000, target)
                - MusicVideoDownloader.ScoreCandidate(untimed, 200_000, target));
    }

    [Fact]
    public void RankCandidates_KeepsACandidateScoringExactlyZero()
    {
        // +30 title, +20 "music video", -50 audio-only marker.
        var target = Target("Artist", "Song");
        var candidate = new MusicVideoDownloader.SearchCandidate(
            "x", "Artist - Song (Music Video) (Official Audio)", "Artist", null);

        Assert.Equal(0, MusicVideoDownloader.ScoreCandidate(candidate, null, target));
        Assert.Single(MusicVideoDownloader.RankCandidates([candidate], null, target));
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

        Assert.True(MusicVideoDownloader.ScoreCandidate(wrong, 200_000, Target(artist, title)) < 0);
        Assert.Empty(MusicVideoDownloader.RankCandidates([wrong], 200_000, Target(artist, title)));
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
            MusicVideoDownloader.RankCandidates(candidates, 200_000, Target("Offset", "Trickin'")).FirstOrDefault()?.Id);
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

        Assert.Equal(75, MusicVideoDownloader.ScoreCandidate(right, 200_000, Target(artist, title)));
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

        Assert.False(MusicVideoDownloader.NamesAnArtist(candidate, MusicVideoDownloader.ArtistKeys(artist)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("¥$")]
    public void NamesAnArtist_NoArtistToLookFor_IsNoEvidence(string artist)
    {
        var candidate = new MusicVideoDownloader.SearchCandidate("x", "Song (Official Video)", "Someone", 200);

        Assert.Null(MusicVideoDownloader.NamesAnArtist(candidate, MusicVideoDownloader.ArtistKeys(artist)));
        Assert.Equal(75, MusicVideoDownloader.ScoreCandidate(candidate, 200_000, Target(artist, "Song")));
    }

    [Theory]
    [InlineData("Juice WRLD", "JuiceWRLD - Lucid Dreams (Official Video)", true)]
    [InlineData("Tay-K", "TayK - The Race", true)]
    [InlineData("T I", "TI - Song", false)] // a run-together name under three letters is too ambiguous
    public void NamesAnArtist_ReadsAMultiWordNameWrittenRunTogether(string artist, string videoTitle, bool expected)
    {
        var candidate = new MusicVideoDownloader.SearchCandidate("x", videoTitle, "Some Uploader", 200);

        Assert.Equal(expected, MusicVideoDownloader.NamesAnArtist(candidate, MusicVideoDownloader.ArtistKeys(artist)));
    }

    [Fact]
    public void ArtistKeys_SplitsEveryJoinerOfACreditAndKeepsTheWholeName()
    {
        Assert.Equal(
            ["clipse", "clipse pusha t", "clipse pusha t malice", "malice", "pusha t"],
            MusicVideoDownloader.ArtistKeys("Clipse, Pusha T & Malice").Order().ToArray());
        Assert.Equal(
            ["drake", "drake feat future", "future"],
            MusicVideoDownloader.ArtistKeys("Drake feat. Future").Order().ToArray());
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

        Assert.True(MusicVideoDownloader.ScoreCandidate(wrong, 200_000, target) < 75);
        Assert.Equal(75, MusicVideoDownloader.ScoreCandidate(right, 200_000, target));
        Assert.Equal("right", MusicVideoDownloader.RankCandidates([wrong, right], 200_000, target).FirstOrDefault()?.Id);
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

        Assert.True(MusicVideoDownloader.ScoreCandidate(wrong, 200_000, Target(artist, title)) < 0);
        Assert.Empty(MusicVideoDownloader.RankCandidates([wrong], 200_000, Target(artist, title)));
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

        Assert.Equal(75, MusicVideoDownloader.ScoreCandidate(right, 200_000, Target(artist, title)));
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
