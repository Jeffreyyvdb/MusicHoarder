using System.Diagnostics;
using FuzzySharp;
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

    [Theory]
    [InlineData("", "Valid Title")]
    [InlineData("   ", "Valid Title")]
    [InlineData("!!!", "Valid Title")]
    [InlineData("Valid Artist", "")]
    [InlineData("Valid Artist", "   ")]
    [InlineData("Valid Artist", "---")]
    public void FindBestMatch_BlankNormalizedQueryFields_ReturnsNotInLibraryWithoutBuildingArtistGroups(
        string artist,
        string title)
    {
        var likedSong = MakeLikedSong("no-id", artist, title);
        var index = BuildIndex(
            new TrackIndexEntry(1, null, "Valid Artist", "Valid Title", EnrichmentStatus.Matched));

        var (status, matched, confidence) = SpotifyTrackLibraryMatcher.FindBestMatch(likedSong, index);

        Assert.Equal(ComparisonMatchStatus.NotInLibrary, status);
        Assert.Null(matched);
        Assert.Null(confidence);
        Assert.False(index.HasArtistGroups);
    }

    [Fact]
    public void TrackIndex_ExactMatchOnly_DoesNotBuildArtistGroups()
    {
        var index = BuildIndex(
            new TrackIndexEntry(1, "spotify:1", "Artist One", "Song One", EnrichmentStatus.Matched),
            new TrackIndexEntry(2, null, "Artist Two", "Song Two", EnrichmentStatus.Matched));

        var byId = SpotifyTrackLibraryMatcher.FindExactMatch("spotify:1", "Other", "Other", index);
        var byName = SpotifyTrackLibraryMatcher.FindBestMatch(
            MakeLikedSong("no-id", "Artist Two", "Song Two"),
            index);

        Assert.NotNull(byId);
        Assert.Equal(ComparisonMatchStatus.InLibrary, byName.Status);
        Assert.False(index.HasArtistGroups);
    }

    [Fact]
    public void FindBestMatch_TitleFuzzyKeys_InitializeLazilyOnlyForPassingArtists()
    {
        var index = BuildIndex(
            new TrackIndexEntry(1, null, "Kendrik Lamar", "HUMBLE", EnrichmentStatus.Matched),
            new TrackIndexEntry(2, null, "Kendrik Lamar", "DNA", EnrichmentStatus.Matched),
            new TrackIndexEntry(3, null, "Mozart Quartet", "Symphony No 40", EnrichmentStatus.Matched),
            new TrackIndexEntry(4, null, "Mozart Quartet", "Requiem", EnrichmentStatus.Matched));

        var (status, matched, _) = SpotifyTrackLibraryMatcher.FindBestMatch(
            MakeLikedSong("no-id", "Kendrick Lamar", "HUMBL"),
            index);

        Assert.Equal(ComparisonMatchStatus.PossibleMatch, status);
        Assert.Equal(1, matched!.Id);
        Assert.True(index.HasArtistGroups);

        var unmatchedGroup = index.ArtistGroups.Single(g => g.NormalizedArtist == "mozart quartet");
        Assert.All(unmatchedGroup.Entries, item => Assert.False(item.HasTitleKey));

        var matchedGroup = index.ArtistGroups.Single(g => g.NormalizedArtist == "kendrik lamar");
        Assert.Contains(matchedGroup.Entries, item => item.HasTitleKey);
    }

    [Fact]
    public void FindBestMatch_CrossArtistScoreTie_PicksEarlierEntryIndex()
    {
        // Artist A appears at index 0 with a non-matching title and again at index 2 with a matching title.
        // Artist B appears at index 1 with the exact same fuzzy score as index 2.
        // Even though Artist A's group is visited first, index 1 must win to match sequential scan order.
        var index = BuildIndex(
            new TrackIndexEntry(10, null, "Kendrik Lamar", "Completely Different", EnrichmentStatus.Matched),
            new TrackIndexEntry(20, null, "Kendrick Lamr", "Blinding Light", EnrichmentStatus.Matched),
            new TrackIndexEntry(30, null, "Kendrik Lamar", "Blinding Light", EnrichmentStatus.Matched));

        var query = MakeLikedSong("no-id", "Kendrick Lamar", "Blinding Lights");

        var actual = SpotifyTrackLibraryMatcher.FindBestMatch(query, index);
        var expected = FindBestMatchBruteForce(query, index);

        Assert.Equal(ComparisonMatchStatus.PossibleMatch, actual.Status);
        Assert.Equal(20, actual.Track!.Id);
        Assert.Equal(expected.Status, actual.Status);
        Assert.Equal(expected.Track?.Id, actual.Track?.Id);
        Assert.Equal(expected.Confidence, actual.Confidence);
    }

    [Fact]
    public void FindBestMatch_DuplicateKeeperOrdering_PrefersKeeperBeforeDuplicateOnTie()
    {
        // TrackIndex.LoadAsync orders keepers before duplicates (OrderBy(IsDuplicate).ThenBy(Id)),
        // so a keeper with a higher Id can appear before a duplicate with a lower Id in Entries.
        var index = BuildIndex(
            new TrackIndexEntry(200, null, "The Weekend", "Blinding Lights", EnrichmentStatus.Matched),
            new TrackIndexEntry(100, null, "The Weekend", "Blinding Lights", EnrichmentStatus.Matched));

        var query = MakeLikedSong("no-id", "The Weeknd", "Blinding Lights");

        var (status, matched, confidence) = SpotifyTrackLibraryMatcher.FindBestMatch(query, index);

        Assert.Equal(ComparisonMatchStatus.PossibleMatch, status);
        Assert.Equal(200, matched!.Id);
        Assert.NotNull(confidence);
    }

    [Fact]
    public void FindBestMatch_MatchesBruteForceReferenceAcrossDiverseCorpus()
    {
        var random = new Random(20261211);
        var artistBases = new[]
        {
            "Kendrick Lamar", "The Weeknd", "Radiohead", "Daft Punk", "Taylor Swift",
            "Miles Davis", "Beyonce", "Frank Ocean", "Arctic Monkeys", "Tame Impala",
            "Billie Eilish", "Kanye West", "Drake", "SZA", "Tyler The Creator",
            "Fleetwood Mac", "Pink Floyd", "Nirvana", "Bjork", "Outkast",
        };
        var titleBases = new[]
        {
            "Blinding Lights", "HUMBLE", "Paranoid Android", "Around The World", "Cruel Summer",
            "So What", "Crazy In Love", "Nights", "Do I Wanna Know", "The Less I Know The Better",
            "Bad Guy", "Runaway", "Gods Plan", "Kill Bill", "See You Again",
            "Dreams", "Comfortably Numb", "Smells Like Teen Spirit", "Hyperballad", "Hey Ya",
        };

        var entries = new List<TrackIndexEntry>
        {
            // Explicit edge cases: blank fields, version qualifiers that bypass exact match, cross-artist ties.
            new(1, null, null, "Blinding Lights", EnrichmentStatus.Pending),
            new(2, null, "The Weeknd", null, EnrichmentStatus.Pending),
            new(3, null, "The Weeknd", "Blinding Lights (Live)", EnrichmentStatus.Matched),
            new(4, null, "The Weeknd", "Blinding Lights (Remix)", EnrichmentStatus.Matched),
            new(5, null, "Kendrik Lamar", "Unrelated Track", EnrichmentStatus.Matched),
            new(6, null, "Kendrick Lamr", "HUMBL", EnrichmentStatus.Matched),
            new(7, null, "Kendrik Lamar", "HUMBL", EnrichmentStatus.Matched),
            new(8, null, "Home", "Suite (Part One)", EnrichmentStatus.Matched),
        };

        var nextId = 100;
        for (var i = 0; i < 180; i++)
        {
            var artist = MutateText(random, artistBases[random.Next(artistBases.Length)]);
            var title = MutateText(random, titleBases[random.Next(titleBases.Length)]);
            entries.Add(new TrackIndexEntry(nextId++, null, artist, title, EnrichmentStatus.Matched));
        }

        var index = new TrackIndex(entries);

        var queries = new List<SpotifyTrackItem>
        {
            MakeLikedSong("q-live", "The Weeknd", "Blinding Lights"),
            MakeLikedSong("q-tie", "Kendrick Lamar", "HUMBLE"),
            MakeLikedSong("q-part", "Home", "Suite (Part Two)"),
            MakeLikedSong("q-blank-a", "", "Blinding Lights"),
            MakeLikedSong("q-blank-t", "The Weeknd", "   "),
            MakeLikedSong("q-punct", "!!!", "???"),
        };

        for (var i = 0; i < 100; i++)
        {
            var artist = i % 5 == 0
                ? $"Unknown Artist {i}"
                : MutateText(random, artistBases[random.Next(artistBases.Length)]);
            var title = i % 7 == 0
                ? $"Unknown Song {i}"
                : MutateText(random, titleBases[random.Next(titleBases.Length)]);
            queries.Add(MakeLikedSong($"q-{i}", artist, title));
        }

        foreach (var query in queries)
        {
            var actual = SpotifyTrackLibraryMatcher.FindBestMatch(query, index);
            var expected = FindBestMatchBruteForce(query, index);

            Assert.Equal(expected.Status, actual.Status);
            Assert.Equal(expected.Track?.Id, actual.Track?.Id);
            Assert.Equal(expected.Confidence, actual.Confidence);
        }
    }

    [Fact]
    public void FindBestMatch_SyntheticBenchmark_50UnmatchedTracksAgainst20000Entries_CompletesQuickly()
    {
        const int artistCount = 1_000;
        const int tracksPerArtist = 20;
        const int queryCount = 50;

        var entries = new List<TrackIndexEntry>(artistCount * tracksPerArtist);
        var id = 1;
        for (var a = 0; a < artistCount; a++)
        {
            var artist = $"Synthetic Band {a:D4} Ensemble";
            for (var t = 0; t < tracksPerArtist; t++)
            {
                entries.Add(new TrackIndexEntry(
                    id++,
                    null,
                    artist,
                    $"Catalog Track {t:D2} Opus {a:D4}",
                    EnrichmentStatus.Matched));
            }
        }

        var index = new TrackIndex(entries);
        var queries = Enumerable.Range(0, queryCount)
            .Select(i => MakeLikedSong(
                $"unmatched-{i}",
                $"Unrelated Performer {i:D3} Quartet",
                $"Nonexistent Single {i:D3}"))
            .ToList();

        var sw = Stopwatch.StartNew();
        foreach (var query in queries)
        {
            var (status, matched, confidence) = SpotifyTrackLibraryMatcher.FindBestMatch(query, index);
            Assert.Equal(ComparisonMatchStatus.NotInLibrary, status);
            Assert.Null(matched);
            Assert.Null(confidence);
        }
        sw.Stop();

        // 50 unmatched tracks against 20,000 entries across 1,000 artists should stay well under a few seconds
        // (and never initialize title FuzzyKeys for artists that fail the artist threshold).
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"Expected fast pruned scan, took {sw.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Equal(artistCount, index.ArtistGroups.Count);
        Assert.All(index.ArtistGroups, group => Assert.All(group.Entries, item => Assert.False(item.HasTitleKey)));
    }

    #endregion

    #region Helpers

    private static (ComparisonMatchStatus Status, ComparisonMatchedTrack? Track, double? Confidence)
        FindBestMatchBruteForce(SpotifyTrackItem likedSong, TrackIndex index)
    {
        if (SpotifyTrackLibraryMatcher.FindExactMatch(likedSong.SpotifyId, likedSong.Artist, likedSong.Title, index) is { } exact)
        {
            return (
                ComparisonMatchStatus.InLibrary,
                new ComparisonMatchedTrack(exact.Entry.Id, exact.Entry.Title, exact.Entry.Artist, exact.Entry.EnrichmentStatus.ToString()),
                exact.Confidence);
        }

        var normalizedArtist = SpotifyTrackLibraryMatcher.Normalize(likedSong.Artist);
        var normalizedTitle = SpotifyTrackLibraryMatcher.Normalize(likedSong.Title);
        TrackIndexEntry? bestFuzzy = null;
        double bestScore = 0;

        foreach (var entry in index.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.NormalizedArtist) || string.IsNullOrWhiteSpace(entry.NormalizedTitle))
                continue;

            var artistScore = Fuzz.WeightedRatio(normalizedArtist, entry.NormalizedArtist);
            var titleScore = Fuzz.WeightedRatio(normalizedTitle, entry.NormalizedTitle);

            if (artistScore >= 85.0 && titleScore >= 85.0)
            {
                var combinedScore = (artistScore + titleScore) / 200.0;
                if (combinedScore > bestScore)
                {
                    bestScore = combinedScore;
                    bestFuzzy = entry;
                }
            }
        }

        if (bestFuzzy is not null)
        {
            return (
                ComparisonMatchStatus.PossibleMatch,
                new ComparisonMatchedTrack(bestFuzzy.Id, bestFuzzy.Title, bestFuzzy.Artist, bestFuzzy.EnrichmentStatus.ToString()),
                Math.Round(bestScore, 2));
        }

        return (ComparisonMatchStatus.NotInLibrary, null, null);
    }

    private static string MutateText(Random random, string value)
    {
        var mode = random.Next(5);
        if (mode == 0 || value.Length <= 2)
            return value;

        var chars = value.ToCharArray().ToList();
        var at = random.Next(chars.Count);
        switch (mode)
        {
            case 1:
                chars.RemoveAt(at);
                break;
            case 2:
                chars[at] = "aeiourstln"[random.Next(10)];
                break;
            case 3:
                chars.Insert(at, "aeiourstln"[random.Next(10)]);
                break;
            default:
                return $"{value} (Live)";
        }

        return new string([.. chars]);
    }

    private static SpotifyTrackItem MakeLikedSong(string spotifyId, string artist, string title) =>
        new(spotifyId, title, artist, "Album", null, 200000, DateTime.UtcNow);

    private static TrackIndex BuildIndex(params TrackIndexEntry[] entries) =>
        new(entries);

    #endregion
}
