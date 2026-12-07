using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Tests.Spotify;

/// <summary>
/// Exercises the pure matching algorithm in isolation, straight against
/// <see cref="SpotifyTrackLibraryMatcher"/> and its <see cref="TrackIndex"/> — no database, Spotify
/// API stub, or comparison service required. These pin the exact-id → normalized → fuzzy priority
/// ladder that <see cref="SpotifyLibraryComparisonService"/> relies on.
/// </summary>
public class SpotifyTrackLibraryMatcherTests
{
    #region Normalize tests

    [Theory]
    [InlineData("Hello World", "hello world")]
    [InlineData("UPPERCASE", "uppercase")]
    [InlineData("Song (feat. Artist)", "song")]
    [InlineData("Song (Remix)", "song")]
    [InlineData("Song [Official Video]", "song")]
    [InlineData("Song ft. Someone", "song")]
    [InlineData("Song feat. Someone", "song")]
    [InlineData("Hello, World!", "hello world")]
    [InlineData("  Extra   Spaces  ", "extra spaces")]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("  ", "")]
    [InlineData("Song (feat. X) [Remix]", "song")]
    public void Normalize_ProducesExpectedOutput(string? input, string expected)
    {
        Assert.Equal(expected, SpotifyTrackLibraryMatcher.Normalize(input));
    }

    #endregion

    #region FindBestMatch tests — exact Spotify ID

    [Fact]
    public void FindBestMatch_ExactSpotifyIdMatch_ReturnsInLibraryWith100Percent()
    {
        var likedSong = MakeLikedSong("spotify:123", "Some Artist", "Some Title");
        var index = BuildIndex(new TrackIndexEntry(1, "spotify:123", "Different Artist", "Different Title", EnrichmentStatus.Matched));

        var (status, matched, confidence) = SpotifyTrackLibraryMatcher.FindBestMatch(likedSong, index);

        Assert.Equal(ComparisonMatchStatus.InLibrary, status);
        Assert.NotNull(matched);
        Assert.Equal(1, matched.Id);
        Assert.Equal(1.0, confidence);
    }

    [Fact]
    public void FindBestMatch_ExactSpotifyIdMatch_CaseInsensitive()
    {
        var likedSong = MakeLikedSong("ABC123", "Artist", "Title");
        var index = BuildIndex(new TrackIndexEntry(1, "abc123", "Artist", "Title", EnrichmentStatus.Pending));

        var (status, _, confidence) = SpotifyTrackLibraryMatcher.FindBestMatch(likedSong, index);

        Assert.Equal(ComparisonMatchStatus.InLibrary, status);
        Assert.Equal(1.0, confidence);
    }

    #endregion

    #region FindBestMatch tests — normalized match

    [Fact]
    public void FindBestMatch_NormalizedArtistAndTitleMatch_ReturnsInLibrary()
    {
        var likedSong = MakeLikedSong("no-match-id", "Artist (feat. Someone)", "Song Title (2019 Remaster)");
        var index = BuildIndex(new TrackIndexEntry(42, null, "Artist", "Song Title", EnrichmentStatus.Matched));

        var (status, matched, confidence) = SpotifyTrackLibraryMatcher.FindBestMatch(likedSong, index);

        Assert.Equal(ComparisonMatchStatus.InLibrary, status);
        Assert.NotNull(matched);
        Assert.Equal(42, matched.Id);
        Assert.Equal(0.95, confidence);
    }

    [Fact]
    public void FindBestMatch_NormalizedMatch_StripsFeaturingAndParentheses()
    {
        var likedSong = MakeLikedSong("no-id", "Drake feat. Lil Wayne", "God's Plan (Official Video)");
        var index = BuildIndex(new TrackIndexEntry(10, null, "Drake", "God's Plan", EnrichmentStatus.Matched));

        var (status, _, _) = SpotifyTrackLibraryMatcher.FindBestMatch(likedSong, index);

        Assert.Equal(ComparisonMatchStatus.InLibrary, status);
    }

    [Theory]
    [InlineData("Song Title (Remix)", "Song Title")]
    [InlineData("Song Title", "Song Title (Live)")]
    [InlineData("Song Title - Acoustic", "Song Title")]
    public void FindBestMatch_SameNameButAnotherVersion_IsNotInLibrary(string liked, string owned)
    {
        // The normalizer drops the qualifier, so only VersionQualifier tells the recordings apart.
        var likedSong = MakeLikedSong("no-match-id", "Artist", liked);
        var index = BuildIndex(new TrackIndexEntry(42, null, "Artist", owned, EnrichmentStatus.Matched));

        var (status, _, _) = SpotifyTrackLibraryMatcher.FindBestMatch(likedSong, index);

        Assert.NotEqual(ComparisonMatchStatus.InLibrary, status);
    }

    [Theory]
    [InlineData("Song (Alice Remix)", "Song (Bob Remix)", false)]
    [InlineData("Song [Bob Remix]", "Song (Bob Remix)", true)]
    [InlineData("Song (feat. X) [Bob Remix]", "Song [Bob Remix]", true)]
    public void FindBestMatch_NamedRemix_IsInLibraryOnlyAsThatRemix(string liked, string owned, bool inLibrary)
    {
        var likedSong = MakeLikedSong("no-match-id", "Artist", liked);
        var index = BuildIndex(new TrackIndexEntry(42, null, "Artist", owned, EnrichmentStatus.Matched));

        var (status, _, _) = SpotifyTrackLibraryMatcher.FindBestMatch(likedSong, index);

        Assert.Equal(inLibrary, status == ComparisonMatchStatus.InLibrary);
    }

    [Theory]
    [InlineData("Home (Part Two)", "Home (Part One)", false)]
    [InlineData("Home (Part Two)", "Home [Pt. 2]", true)]
    [InlineData("Home (Part II)", "Home (Part 2)", true)]
    [InlineData("Mixtape (Vol. 1)", "Mixtape (Vol. 2)", false)]
    [InlineData("Home (Part XII)", "Home (Part XI)", false)]
    [InlineData("Home (Part XII)", "Home (Pt. 12)", true)]
    [InlineData("Home (Part Twelve)", "Home (Part XII)", true)]
    [InlineData("Mixtape (Vol. XL)", "Mixtape (Vol. 40)", true)]
    [InlineData("Song (Parti Remake)", "Song", true)]
    [InlineData("Home (Part2)", "Home (Part1)", false)]
    [InlineData("Home (Part2)", "Home (Part 2)", true)]
    [InlineData("Home (Part \u0662)", "Home (Part \u0661)", false)]
    [InlineData("Home (Part \u0662)", "Home (Part 2)", true)]
    [InlineData("Song (Part Two)", "Song", false)]
    [InlineData("Song (Bonus Track)", "Song", true)]
    public void FindBestMatch_PartNumberInBrackets_IsInLibraryOnlyAsThatPart(string liked, string owned, bool inLibrary)
    {
        var likedSong = MakeLikedSong("no-match-id", "Artist", liked);
        var index = BuildIndex(new TrackIndexEntry(42, null, "Artist", owned, EnrichmentStatus.Matched));

        var (status, _, _) = SpotifyTrackLibraryMatcher.FindBestMatch(likedSong, index);

        Assert.Equal(inLibrary, status == ComparisonMatchStatus.InLibrary);
    }

    [Theory]
    [InlineData("Dreams - 2004 Remaster", "dreams")]
    [InlineData("Dreams (2004 Remaster)", "dreams")]
    [InlineData("My Life (feat. Lil Wayne)", "my life")]
    [InlineData("Rich MF feat. Lil Durk", "rich mf")]
    [InlineData("Home - Part Two", "home part two")]
    [InlineData("Antidote (Alice Remix)", "antidote alice remix")]
    [InlineData("Notorious B.I.G. (feat. Lil' Kim & Puff Daddy) - 2005 Remaster", "notorious big")]
    [InlineData("Song (Live at Wembley, 2004 Remaster)", "song live at wembley")]
    [InlineData("Song - Live (2004 Remaster)", "song live")]
    [InlineData("Song (Live) - 2004 Remaster", "song live")]
    [InlineData("Song (feat. Guest - Live)", "song live")]
    [InlineData("Song (feat. A, B & C)", "song")]
    [InlineData("Song - Live, 2004 Remaster (Paris)", "song live paris")]
    [InlineData("Home - 2004 Remaster (Part Two)", "home part two")]
    public void VersionedTitle_KeepsWhatTellsRecordingsApart(string title, string expected) =>
        Assert.Equal(expected, SpotifyTrackLibraryMatcher.VersionedTitle(title));

    [Fact]
    public void FindBestMatch_AnotherVersionFirst_StillFindsTheSameVersion()
    {
        var likedSong = MakeLikedSong("no-match-id", "Artist", "Song Title");
        var index = BuildIndex(
            new TrackIndexEntry(1, null, "Artist", "Song Title (Live)", EnrichmentStatus.Matched),
            new TrackIndexEntry(2, null, "Artist", "Song Title", EnrichmentStatus.Matched));

        var (status, matched, _) = SpotifyTrackLibraryMatcher.FindBestMatch(likedSong, index);

        Assert.Equal((ComparisonMatchStatus.InLibrary, 2), (status, matched?.Id));
    }

    #endregion

    #region FindBestMatch tests — fuzzy match

    [Fact]
    public void FindBestMatch_FuzzyMatch_ReturnsPossibleMatchWithScore()
    {
        var likedSong = MakeLikedSong("no-id", "Kendrick Lamar", "HUMBLE");
        var index = BuildIndex(new TrackIndexEntry(99, null, "Kendrik Lamar", "HUMBLE", EnrichmentStatus.Matched));

        var (status, matched, confidence) = SpotifyTrackLibraryMatcher.FindBestMatch(likedSong, index);

        Assert.Equal(ComparisonMatchStatus.PossibleMatch, status);
        Assert.NotNull(matched);
        Assert.Equal(99, matched.Id);
        Assert.NotNull(confidence);
        Assert.True(confidence >= 0.85);
    }

    [Fact]
    public void FindBestMatch_FuzzyMatch_PicksBestCandidate()
    {
        var likedSong = MakeLikedSong("no-id", "The Weeknd", "Blinding Lights");
        var index = BuildIndex(
            new TrackIndexEntry(1, null, "The Weekend", "Blinding Lights", EnrichmentStatus.Matched),
            new TrackIndexEntry(2, null, "The Weeknd", "Blinding Light", EnrichmentStatus.Matched));

        var (status, matched, _) = SpotifyTrackLibraryMatcher.FindBestMatch(likedSong, index);

        Assert.Equal(ComparisonMatchStatus.PossibleMatch, status);
        Assert.NotNull(matched);
    }

    #endregion

    #region FindBestMatch tests — no match

    [Fact]
    public void FindBestMatch_NoMatch_ReturnsNotInLibrary()
    {
        var likedSong = MakeLikedSong("no-id", "Completely Unknown Artist", "Totally Different Song");
        var index = BuildIndex(
            new TrackIndexEntry(1, null, "Artist A", "Song A", EnrichmentStatus.Matched),
            new TrackIndexEntry(2, null, "Artist B", "Song B", EnrichmentStatus.Pending));

        var (status, matched, confidence) = SpotifyTrackLibraryMatcher.FindBestMatch(likedSong, index);

        Assert.Equal(ComparisonMatchStatus.NotInLibrary, status);
        Assert.Null(matched);
        Assert.Null(confidence);
    }

    [Fact]
    public void FindBestMatch_EmptyIndex_ReturnsNotInLibrary()
    {
        var likedSong = MakeLikedSong("some-id", "Artist", "Title");
        var index = BuildIndex();

        var (status, matched, confidence) = SpotifyTrackLibraryMatcher.FindBestMatch(likedSong, index);

        Assert.Equal(ComparisonMatchStatus.NotInLibrary, status);
        Assert.Null(matched);
        Assert.Null(confidence);
    }

    #endregion

    #region FindBestMatch tests — priority ordering

    [Fact]
    public void FindBestMatch_PrefersExactIdOverNormalizedMatch()
    {
        var likedSong = MakeLikedSong("spotify:exact", "Artist", "Title");
        var index = BuildIndex(
            new TrackIndexEntry(1, "spotify:exact", "Different", "Different", EnrichmentStatus.Pending),
            new TrackIndexEntry(2, null, "Artist", "Title", EnrichmentStatus.Matched));

        var (status, matched, confidence) = SpotifyTrackLibraryMatcher.FindBestMatch(likedSong, index);

        Assert.Equal(ComparisonMatchStatus.InLibrary, status);
        Assert.Equal(1, matched!.Id);
        Assert.Equal(1.0, confidence);
    }

    [Fact]
    public void FindBestMatch_PrefersNormalizedOverFuzzy()
    {
        var likedSong = MakeLikedSong("no-id", "Artist Name", "Song Title");
        var index = BuildIndex(
            new TrackIndexEntry(1, null, "Artist Name", "Song Title", EnrichmentStatus.Matched),
            new TrackIndexEntry(2, null, "Artist Nme", "Song Title", EnrichmentStatus.Matched));

        var (status, matched, confidence) = SpotifyTrackLibraryMatcher.FindBestMatch(likedSong, index);

        Assert.Equal(ComparisonMatchStatus.InLibrary, status);
        Assert.Equal(1, matched!.Id);
        Assert.Equal(0.95, confidence);
    }

    #endregion

    #region Edge cases

    [Fact]
    public void FindBestMatch_SkipsEntriesWithNullArtistOrTitle_InFuzzyMatching()
    {
        var likedSong = MakeLikedSong("no-id", "Artist", "Title");
        var index = BuildIndex(
            new TrackIndexEntry(1, null, null, "Title", EnrichmentStatus.Pending),
            new TrackIndexEntry(2, null, "Artist", null, EnrichmentStatus.Pending));

        var (status, _, _) = SpotifyTrackLibraryMatcher.FindBestMatch(likedSong, index);

        Assert.Equal(ComparisonMatchStatus.NotInLibrary, status);
    }

    [Fact]
    public void FindBestMatch_MatchedTrack_IncludesEnrichmentStatus()
    {
        var likedSong = MakeLikedSong("spotify:x", "A", "B");
        var index = BuildIndex(new TrackIndexEntry(5, "spotify:x", "A", "B", EnrichmentStatus.NeedsReview));

        var (_, matched, _) = SpotifyTrackLibraryMatcher.FindBestMatch(likedSong, index);

        Assert.NotNull(matched);
        Assert.Equal("NeedsReview", matched.EnrichmentStatus);
    }

    #endregion

    #region Helpers

    private static SpotifyTrackItem MakeLikedSong(string spotifyId, string artist, string title) =>
        new(spotifyId, title, artist, "Album", null, 200000, DateTime.UtcNow);

    private static TrackIndex BuildIndex(params TrackIndexEntry[] entries) =>
        new(entries);

    #endregion
}
