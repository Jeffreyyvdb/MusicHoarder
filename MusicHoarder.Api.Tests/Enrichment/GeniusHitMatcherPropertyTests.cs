using CsCheck;
using FuzzySharp;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Matching;

namespace MusicHoarder.Api.Tests.Enrichment;

public class GeniusHitMatcherPropertyTests
{
    private const double TitleThreshold = 85;
    private const double ArtistThreshold = 85;

    private static Gen<string> Name(char from, char to) =>
        Gen.String[Gen.Char[from, to], 4, 9].Select(s => char.ToUpperInvariant(s[0]) + s[1..]);

    private static readonly Gen<string> NameA = Name('a', 'm');
    private static readonly Gen<string> NameB = Name('n', 'z');

    private static GeniusHit Hit(string title, string artist, int? year = null) =>
        new(1, title, artist, "complete", false, year);

    [Fact]
    [Trait("Regression", "#752")]
    public void A_hit_by_an_artist_featured_in_the_songs_credit_is_not_the_songs_page()
    {
        Gen.Select(NameA, NameB, Gen.OneOf(", ", " & ", " feat. "), NameA)
            .Sample((lead, featured, joiner, title) =>
                Assert.Null(GeniusHitMatcher.Pick([Hit(title, featured)], title, $"{lead}{joiner}{featured}", null, TitleThreshold, ArtistThreshold)));
    }

    [Fact]
    [Trait("Regression", "#752")]
    public void A_hit_whose_artist_is_one_word_of_a_longer_name_is_not_the_songs_page()
    {
        Gen.Select(NameA, NameB, NameA, Gen.Bool)
            .Select((first, second, title, keepFirst) => (Artist: $"{first} {second}", Part: keepFirst ? first : second, Title: title))
            .Where(c => Fuzz.Ratio(TitleNormalizer.NormalizeForSearch(c.Artist), TitleNormalizer.NormalizeForSearch(c.Part)) < ArtistThreshold)
            .Sample(c => Assert.Null(GeniusHitMatcher.Pick([Hit(c.Title, c.Part)], c.Title, c.Artist, null, TitleThreshold, ArtistThreshold)));
    }

    [Fact]
    [Trait("Regression", "#752")]
    public void The_songs_lead_artist_and_title_pick_the_hit()
    {
        Gen.Select(NameA, NameB, NameA)
            .Sample((lead, featured, title) =>
                Assert.NotNull(GeniusHitMatcher.Pick([Hit(title, lead)], title, $"{lead}, {featured}", null, TitleThreshold, ArtistThreshold)));
    }

    [Fact]
    [Trait("Regression", "#752")]
    public void A_generic_title_needs_the_same_known_year_on_both_sides()
    {
        Gen.Select(NameA, Gen.OneOf("Intro", "Outro", "Interlude", "Skit", "Interlude 2", "Skit #3", "Interlude II"),
                Gen.Int[1990, 2026].Nullable(), Gen.Int[0, 2])
            .Sample((artist, title, songYear, hitYearKind) =>
            {
                int? hitYear = hitYearKind switch { 0 => songYear, 1 => (songYear ?? 2000) + 1, _ => null };
                var picked = GeniusHitMatcher.Pick([Hit(title, artist, hitYear)], title, artist, songYear, TitleThreshold, ArtistThreshold);
                Assert.Equal(songYear is not null && songYear == hitYear, picked is not null);
            });
    }
}
