using System.Diagnostics;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Metadata;
using Xunit.Abstractions;

namespace MusicHoarder.Api.Tests.Library;

/// <summary>
/// The rules behind "keep playing after the queue runs dry". These live once, on the server, so
/// both clients get the same station — the pinning that <c>AlbumProjectionTests</c> exists for,
/// applied to the same lesson.
/// </summary>
public class RadioRankerTests(ITestOutputHelper output)
{
    private static readonly DateTime Now = new(2026, 8, 26, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Continues_playing_when_the_seed_album_holds_one_track()
    {
        // The reported bug: a single-track album ends and nothing follows.
        var seed = Row(1, artist: "Kanye West", album: "Only Track");
        var ids = Rank(seed, [seed, Row(2, artist: "Kanye West", album: "Graduation")]);

        Assert.Equal([2], ids);
    }

    [Fact]
    public void Prefers_the_seed_artist_over_an_unrelated_one()
    {
        var seed = Row(1, artist: "Kanye West");
        var ids = Rank(seed, [seed, Row(2, artist: "Adele"), Row(3, artist: "Kanye West")]);

        Assert.Equal(3, ids[0]);
    }

    [Fact]
    public void Matches_on_the_lead_artist_the_library_displays()
    {
        // AlbumArtist wins over the track credit, and folds to its first name — the web's artistOf.
        var seed = Row(1, artist: "Jay-Z feat. Rihanna", albumArtist: "Jay-Z");
        var ids = Rank(seed, [seed, Row(2, artist: "Nas"), Row(3, artist: "Jay-Z & Kanye West")]);

        Assert.Equal(3, ids[0]);
    }

    [Fact]
    public void Links_two_tracks_through_a_shared_feature_when_no_lead_matches()
    {
        var seed = Row(1, artist: "Drake", artists: "Drake;Rihanna");
        var ids = Rank(seed, [seed, Row(2, artist: "Coldplay"), Row(3, artist: "Eminem", artists: "Eminem;Rihanna")]);

        Assert.Equal(3, ids[0]);
    }

    [Fact]
    public void Treats_a_shared_artist_mbid_as_the_same_artist_across_spellings()
    {
        var mbid = "164f0d73-1234-4e2c-8743-d77bf2191051";
        var seed = Row(1, artist: "Ms. Lauryn Hill", artistMbids: mbid);
        var ids = Rank(seed, [seed, Row(2, artist: "Someone Else"), Row(3, artist: "Lauryn Hill", artistMbids: mbid)]);

        Assert.Equal(3, ids[0]);
    }

    [Fact]
    public void Falls_back_to_genre_and_era_when_no_artist_relates()
    {
        var seed = Row(1, artist: "A", genre: "Hip-Hop/Rap", year: 2004);
        var ids = Rank(seed, [
            seed,
            Row(2, artist: "B", genre: "Classical", year: 1890),
            Row(3, artist: "C", genre: "Rap", year: 2005),
        ]);

        Assert.Equal(3, ids[0]);
    }

    [Fact]
    public void Never_returns_the_seed_or_anything_already_queued()
    {
        var seed = Row(1, artist: "A");
        var ids = RadioRanker.Rank(
            seed,
            [seed, Row(2, artist: "A"), Row(3, artist: "A")],
            new HashSet<int> { 2 },
            limit: 10,
            Now);

        Assert.Equal([3], ids);
    }

    [Fact]
    public void Pushes_down_a_track_played_minutes_ago()
    {
        var seed = Row(1, artist: "A");
        var ids = Rank(seed, [
            seed,
            Row(2, artist: "A", lastPlayedAtUtc: Now.AddMinutes(-20)),
            Row(3, artist: "A"),
        ]);

        Assert.Equal(3, ids[0]);
    }

    [Fact]
    public void Pushes_down_a_skit_shorter_than_a_minute()
    {
        var seed = Row(1, artist: "A");
        var ids = Rank(seed, [seed, Row(2, artist: "A", durationSeconds: 18), Row(3, artist: "A", durationSeconds: 200)]);

        Assert.Equal(3, ids[0]);
    }

    [Fact]
    public void Prefers_a_liked_track_between_two_equal_neighbours()
    {
        // Same artist, same everything: taste is what separates them.
        var seed = Row(1, artist: "A");
        var ids = Rank(seed, [seed, Row(2, artist: "A"), Row(3, artist: "A", likedAtUtc: Now.AddDays(-30))]);

        Assert.Equal(3, ids[0]);
    }

    [Fact]
    public void Widens_past_one_artist_instead_of_playing_a_whole_discography()
    {
        var seed = Row(1, artist: "A");
        var candidates = new List<RadioTrackRow> { seed };
        for (var id = 10; id < 20; id++) candidates.Add(Row(id, artist: "A"));
        // Weaker matches — a different artist, same genre — that a pure score sort would never reach.
        for (var id = 20; id < 25; id++) candidates.Add(Row(id, artist: "B", genre: "Rap"));

        var ids = Rank(seed, candidates, limit: 6);

        Assert.Equal(6, ids.Count);
        Assert.Equal(3, ids.Count(id => id is >= 10 and < 20));
    }

    [Fact]
    public void Never_stacks_more_than_two_tracks_by_one_artist_back_to_back()
    {
        var seed = Row(1, artist: "A");
        var candidates = new List<RadioTrackRow> { seed };
        for (var id = 10; id < 16; id++) candidates.Add(Row(id, artist: "A"));
        for (var id = 20; id < 26; id++) candidates.Add(Row(id, artist: "B", genre: "Rap"));

        var picked = Rank(seed, candidates, limit: 8)
            .Select(id => id < 20 ? "A" : "B")
            .ToList();

        var run = 1;
        for (var i = 1; i < picked.Count; i++)
        {
            run = picked[i] == picked[i - 1] ? run + 1 : 1;
            Assert.True(run <= 2, $"three in a row by {picked[i]}: {string.Join(",", picked)}");
        }
    }

    [Fact]
    public void Repeats_an_artist_rather_than_returning_a_short_list()
    {
        // A library of one artist still has to keep playing — silence is the bug being fixed.
        var seed = Row(1, artist: "A");
        var candidates = new List<RadioTrackRow> { seed };
        for (var id = 10; id < 20; id++) candidates.Add(Row(id, artist: "A"));

        Assert.Equal(8, Rank(seed, candidates, limit: 8).Count);
    }

    [Fact]
    public void Gives_the_same_station_for_the_same_seed_every_time()
    {
        // The tie-break spread is a stable hash, not a random number: a restart must not reshuffle
        // the station, and the phone and the browser must agree about it.
        var seed = Row(1, artist: "A");
        var candidates = new List<RadioTrackRow> { seed };
        for (var id = 10; id < 40; id++) candidates.Add(Row(id, artist: "A", genre: "Rap"));

        Assert.Equal(Rank(seed, candidates, limit: 10), Rank(seed, candidates, limit: 10));
    }

    [Fact]
    public void Gives_two_different_seeds_two_different_stations()
    {
        var candidates = new List<RadioTrackRow>();
        for (var id = 10; id < 60; id++) candidates.Add(Row(id, artist: "A", genre: "Rap"));

        var first = Rank(Row(1, artist: "A", genre: "Rap"), candidates, limit: 10);
        var second = Rank(Row(2, artist: "A", genre: "Rap"), candidates, limit: 10);

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void Returns_nothing_when_the_library_holds_only_the_seed()
    {
        var seed = Row(1, artist: "A");
        Assert.Empty(Rank(seed, [seed]));
    }

    [Fact]
    public void Matches_reference_ordering_on_large_multi_artist_library()
    {
        var library = BuildLibrary(trackCount: 1_500, artistCount: 40);
        var seeds = new[]
        {
            library[0],
            library[17],
            library[42] with { Genre = null, Album = null, Label = null },
            library[99] with { ArtistMusicBrainzIds = null, Artists = null },
        };
        var exclude = new HashSet<int> { 3, 19, 44, 105, 512 };

        foreach (var seed in seeds)
        {
            var expected = ReferenceRank(seed, library, exclude, limit: 50, Now);
            var actual = RadioRanker.Rank(seed, library, exclude, limit: 50, Now);

            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void Matches_reference_ordering_on_large_single_artist_library()
    {
        var library = BuildLibrary(trackCount: 500, artistCount: 1);
        var seed = library[0];
        var exclude = new HashSet<int> { 2, 7, 13 };

        foreach (var limit in new[] { 1, 10, 50 })
        {
            var expected = ReferenceRank(seed, library, exclude, limit, Now);
            var actual = RadioRanker.Rank(seed, library, exclude, limit, Now);

            Assert.Equal(limit, actual.Count);
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void Preserves_whitespace_and_delimiter_handling_for_mbids_credits_and_genres()
    {
        var seed = Row(
            1,
            artist: "Main Artist feat. Guest One",
            albumArtist: "  Main Artist  ",
            artists: "Main Artist ; Guest One",
            artistMbids: "  MBID-ONE ; ; mbid-two ",
            album: "  The Album (Deluxe) ",
            genre: " Hip-Hop / ; , Rap | ",
            label: "  Indie Label  ",
            year: 2015);

        var candidates = new List<RadioTrackRow>
        {
            seed,
            // Matches MBID case-insensitively across empty/whitespace segments
            Row(2, artist: "Alias Name", artistMbids: " ;  mbid-ONE  ; ; "),
            // Matches credited artist only via AlbumArtist fallback when Artists/Artist are blank
            Row(3, artist: "   ", albumArtist: "Guest One", artists: "   "),
            // Matches genre across mixed delimiters and whitespace
            Row(4, artist: "Other", genre: " | ; rap , / "),
            // Blank artist / album / label / genre
            Row(5, artist: null, albumArtist: null, album: "   ", genre: "   ", label: "   "),
            Row(6, artist: null, albumArtist: null, album: null, genre: null, label: null),
            Row(7, artist: null, albumArtist: null, album: "", genre: "", label: ""),
            // Unrelated artist with same album and label after normalization
            Row(8, artist: "Third Artist", album: "the album", label: "indie label"),
        };

        var expected = ReferenceRank(seed, candidates, new HashSet<int>(), limit: 10, Now);
        var actual = RadioRanker.Rank(seed, candidates, new HashSet<int>(), limit: 10, Now);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Benchmarks_ten_thousand_track_library()
    {
        var multiArtist = BuildLibrary(trackCount: 10_000, artistCount: 250);
        var singleArtist = BuildLibrary(trackCount: 10_000, artistCount: 1);
        var exclude = new HashSet<int> { 2, 5, 11, 23, 47 };

        // Warmup
        _ = RadioRanker.Rank(multiArtist[0], multiArtist, exclude, limit: 50, Now);
        _ = RadioRanker.Rank(singleArtist[0], singleArtist, exclude, limit: 50, Now);

        const int iterations = 10;

        var multiBeforeAlloc = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        IReadOnlyList<int> multiResult = [];
        for (var i = 0; i < iterations; i++)
            multiResult = RadioRanker.Rank(multiArtist[0], multiArtist, exclude, limit: 50, Now);
        sw.Stop();
        var multiAllocPerCall = (GC.GetAllocatedBytesForCurrentThread() - multiBeforeAlloc) / iterations;
        var multiMsPerCall = sw.Elapsed.TotalMilliseconds / iterations;

        var singleBeforeAlloc = GC.GetAllocatedBytesForCurrentThread();
        sw.Restart();
        IReadOnlyList<int> singleResult = [];
        for (var i = 0; i < iterations; i++)
            singleResult = RadioRanker.Rank(singleArtist[0], singleArtist, exclude, limit: 50, Now);
        sw.Stop();
        var singleAllocPerCall = (GC.GetAllocatedBytesForCurrentThread() - singleBeforeAlloc) / iterations;
        var singleMsPerCall = sw.Elapsed.TotalMilliseconds / iterations;

        output.WriteLine($"10k multi-artist:  {multiMsPerCall:F2} ms/call, {multiAllocPerCall:N0} B/call");
        output.WriteLine($"10k single-artist: {singleMsPerCall:F2} ms/call, {singleAllocPerCall:N0} B/call");

        Assert.Equal(50, multiResult.Count);
        Assert.Equal(50, multiResult.Distinct().Count());
        Assert.Equal(50, singleResult.Count);
        Assert.Equal(50, singleResult.Distinct().Count());
    }

    private static List<RadioTrackRow> BuildLibrary(int trackCount, int artistCount)
    {
        var library = new List<RadioTrackRow>(trackCount);
        for (var id = 1; id <= trackCount; id++)
        {
            var artistIndex = id % artistCount;
            var guestIndex = (id * 7) % Math.Max(artistCount, 13);
            var artistName = $"Artist {artistIndex}";
            library.Add(new RadioTrackRow(
                Id: id,
                Artist: id % 4 == 0 ? $"{artistName} feat. Guest {guestIndex}" : artistName,
                AlbumArtist: id % 5 == 0 ? null : artistName,
                Artists: id % 3 == 0 ? $"{artistName};Guest {guestIndex}" : artistName,
                ArtistMusicBrainzIds: id % 3 == 0 ? $"mbid-{artistIndex};mbid-g{guestIndex}" : null,
                Album: $"Album {id % 120}",
                Genre: $"Genre {id % 11}/Genre {id % 5};Style {id % 7}",
                Label: id % 6 == 0 ? null : $"Label {id % 25}",
                Year: 1975 + (id % 50),
                DurationSeconds: 30 + (id % 300),
                PlayCount: id % 12,
                LikedAtUtc: id % 7 == 0 ? Now.AddDays(-id % 90) : null,
                LastPlayedAtUtc: id % 9 == 0 ? Now.AddHours(-(id % 72)) : null,
                IsBuilt: id % 10 != 0));
        }
        return library;
    }

    /// <summary>
    /// Straightforward full-sort + linear-scan reference implementation matching the original
    /// <see cref="RadioRanker"/> specification, used to verify bit-for-bit parity.
    /// </summary>
    private static List<int> ReferenceRank(
        RadioTrackRow seed,
        IEnumerable<RadioTrackRow> candidates,
        IReadOnlySet<int> exclude,
        int limit,
        DateTime nowUtc)
    {
        if (limit <= 0) return [];

        static string Lead(RadioTrackRow r)
        {
            var credit = string.IsNullOrWhiteSpace(r.AlbumArtist) ? r.Artist : r.AlbumArtist;
            return TitleNormalizer.NormalizeForSearch(ArtistCreditNormalizer.GetPrimaryArtist(credit));
        }

        static HashSet<string> Credits(RadioTrackRow r)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var src in new[] { r.Artists, r.Artist, r.AlbumArtist })
            {
                if (string.IsNullOrWhiteSpace(src)) continue;
                foreach (var name in ArtistCreditNormalizer.SplitArtists(src))
                {
                    var key = TitleNormalizer.NormalizeForSearch(name);
                    if (key.Length > 0) set.Add(key);
                }
            }
            return set;
        }

        static HashSet<string> Mbids(RadioTrackRow r)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(r.ArtistMusicBrainzIds)) return set;
            foreach (var id in r.ArtistMusicBrainzIds.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                set.Add(id);
            return set;
        }

        static HashSet<string> Genres(RadioTrackRow r)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(r.Genre)) return set;
            foreach (var part in r.Genre.Split([';', '/', ',', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var key = TitleNormalizer.NormalizeForSearch(part);
                if (key.Length > 0) set.Add(key);
            }
            return set;
        }

        static double Jitter(int seedId, int candidateId)
        {
            unchecked
            {
                var h = 2166136261u;
                h = (h ^ (uint)seedId) * 16777619u;
                h = (h ^ (uint)candidateId) * 16777619u;
                h ^= h >> 13;
                h *= 0x5bd1e995u;
                h ^= h >> 15;
                return h / (double)uint.MaxValue;
            }
        }

        var seedLead = Lead(seed);
        var seedCredits = Credits(seed);
        var seedMbids = Mbids(seed);
        var seedGenres = Genres(seed);
        var seedAlbum = TitleNormalizer.NormalizeForSearch(seed.Album);
        var seedLabel = TitleNormalizer.NormalizeForSearch(seed.Label);

        var scored = new List<(int Id, double Score, string LeadKey)>();
        foreach (var row in candidates)
        {
            if (row.Id == seed.Id || exclude.Contains(row.Id)) continue;
            var lead = Lead(row);
            double score = 0;
            if (seedMbids.Count > 0 && Mbids(row).Overlaps(seedMbids)) score = 45;
            else if (seedLead.Length > 0 && lead == seedLead) score = 50;
            else if (seedCredits.Count > 0 && Credits(row).Overlaps(seedCredits)) score = 34;

            if (seedAlbum.Length > 0 && TitleNormalizer.NormalizeForSearch(row.Album) == seedAlbum) score += 20;

            var candGenres = Genres(row);
            if (seedGenres.Count > 0 && candGenres.Count > 0)
            {
                var shared = seedGenres.Count(candGenres.Contains);
                if (shared > 0) score += ((double)shared / (seedGenres.Count + candGenres.Count - shared)) * 26;
            }

            if (seed.Year is { } sy && row.Year is { } ry)
                score += 15 * Math.Max(0, 1 - (Math.Abs(sy - ry) / 15.0));

            if (seedLabel.Length > 0 && TitleNormalizer.NormalizeForSearch(row.Label) == seedLabel) score += 5;
            if (row.LikedAtUtc is not null) score += 12;
            if (row.PlayCount > 0) score += Math.Min(8, Math.Log2(1 + row.PlayCount) * 3);
            if (row.LastPlayedAtUtc is { } played)
            {
                var since = nowUtc - played;
                if (since < TimeSpan.FromHours(6)) score -= 30;
                else if (since < TimeSpan.FromDays(2)) score -= 10;
            }
            if (row.DurationSeconds is { } seconds && seconds > 0 && seconds < 60) score -= 22;
            if (!row.IsBuilt) score -= 6;
            score += Jitter(seed.Id, row.Id) * 6;

            scored.Add((row.Id, score, lead));
        }

        scored.Sort((a, b) =>
        {
            var byScore = b.Score.CompareTo(a.Score);
            return byScore != 0 ? byScore : a.Id.CompareTo(b.Id);
        });

        var picked = new List<int>(Math.Min(limit, scored.Count));
        var perArtist = new Dictionary<string, int>(StringComparer.Ordinal);
        var consecutive = 0;
        var lastLead = string.Empty;

        while (picked.Count < limit && scored.Count > 0)
        {
            var index = scored.FindIndex(c =>
                perArtist.GetValueOrDefault(c.LeadKey) < 3 && !(c.LeadKey == lastLead && consecutive >= 2));
            if (index < 0)
                index = scored.FindIndex(c => !(c.LeadKey == lastLead && consecutive >= 2));
            if (index < 0)
                index = 0;

            var chosen = scored[index];
            scored.RemoveAt(index);
            picked.Add(chosen.Id);

            perArtist[chosen.LeadKey] = perArtist.GetValueOrDefault(chosen.LeadKey) + 1;
            consecutive = chosen.LeadKey == lastLead ? consecutive + 1 : 1;
            lastLead = chosen.LeadKey;
        }

        return picked;
    }

    private static IReadOnlyList<int> Rank(
        RadioTrackRow seed, IEnumerable<RadioTrackRow> candidates, int limit = 10) =>
        RadioRanker.Rank(seed, candidates, new HashSet<int>(), limit, Now);

    private static RadioTrackRow Row(
        int id,
        string? artist = null,
        string? albumArtist = null,
        string? artists = null,
        string? artistMbids = null,
        string? album = null,
        string? genre = null,
        string? label = null,
        int? year = null,
        int? durationSeconds = 200,
        int playCount = 0,
        DateTime? likedAtUtc = null,
        DateTime? lastPlayedAtUtc = null,
        bool isBuilt = true) =>
        new(id, artist, albumArtist, artists, artistMbids, album, genre, label, year,
            durationSeconds, playCount, likedAtUtc, lastPlayedAtUtc, isBuilt);
}
