using MusicHoarder.Api.Library;

namespace MusicHoarder.Api.Tests.Library;

public class LibraryAttributesTests
{
    [Fact]
    public void SplitGenres_splits_trims_and_deduplicates_case_insensitively()
    {
        var result = LibraryAttributes.SplitGenres("Hip Hop; rap ; hip hop; ; Electronic;RAP");

        Assert.Equal(["Hip Hop", "rap", "Electronic"], result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ;  ; ")]
    public void SplitGenres_returns_empty_for_missing_or_blank_input(string? raw)
    {
        Assert.Empty(LibraryAttributes.SplitGenres(raw));
    }

    [Theory]
    [InlineData("Jazz; Soul", "jazz", true)]
    [InlineData("Jazz; Soul", "SOUL", true)]
    [InlineData("Jazz; Soul", "Rock", false)]
    [InlineData("Jazz Fusion", "Jazz", false)]
    [InlineData(null, "Jazz", false)]
    public void HasGenre_matches_individual_genre_tokens_case_insensitively(string? raw, string target, bool expected)
    {
        Assert.Equal(expected, LibraryAttributes.HasGenre(raw, target));
    }

    [Theory]
    [InlineData(1979, "1970s", "1970s", 1970)]
    [InlineData(1980, "1980s", "1980s", 1980)]
    [InlineData(1989, "1980s", "1980s", 1980)]
    [InlineData(1990, "1990s", "1990s", 1990)]
    [InlineData(1999, "1990s", "1990s", 1990)]
    [InlineData(2000, "2000s", "2000s", 2000)]
    [InlineData(2024, "2020s", "2020s", 2020)]
    [InlineData(0, "unknown", "Unknown", null)]
    [InlineData(-5, "unknown", "Unknown", null)]
    [InlineData(null, "unknown", "Unknown", null)]
    public void DecadeBucketFor_respects_decade_boundaries_and_unknown_bucket(
        int? year, string expectedKey, string expectedLabel, int? expectedStart)
    {
        var (key, label, startYear) = LibraryAttributes.DecadeBucketFor(year);

        Assert.Equal(expectedKey, key);
        Assert.Equal(expectedLabel, label);
        Assert.Equal(expectedStart, startYear);
    }

    [Theory]
    [InlineData(1990, "1990s", true)]
    [InlineData(1999, "1990s", true)]
    [InlineData(1995, "1990", true)]
    [InlineData(1989, "1990s", false)]
    [InlineData(2000, "1990s", false)]
    [InlineData(null, "unknown", true)]
    [InlineData(0, "UNKNOWN", true)]
    [InlineData(1995, "unknown", false)]
    [InlineData(1995, "not-a-decade", false)]
    public void MatchesDecade_evaluates_boundaries_and_unknown(int? year, string decade, bool expected)
    {
        Assert.Equal(expected, LibraryAttributes.MatchesDecade(year, decade));
    }

    [Theory]
    [InlineData(".flac", true, false)]
    [InlineData("FLAC", true, false)]
    [InlineData(".alac", true, false)]
    [InlineData(".wav", true, false)]
    [InlineData(".aiff", true, false)]
    [InlineData(".aif", true, false)]
    [InlineData(".ape", true, false)]
    [InlineData(".wv", true, false)]
    [InlineData(".mp3", false, true)]
    [InlineData(".m4a", false, true)]
    [InlineData(".aac", false, true)]
    [InlineData(".ogg", false, true)]
    [InlineData(".opus", false, true)]
    [InlineData(".wma", false, true)]
    [InlineData("", false, false)]
    [InlineData(null, false, false)]
    public void Format_classification_distinguishes_lossless_and_lossy(string? extension, bool lossless, bool lossy)
    {
        Assert.Equal(lossless, LibraryAttributes.IsLossless(extension));
        Assert.Equal(lossy, LibraryAttributes.IsLossy(extension));
        Assert.Equal(lossless, LibraryAttributes.MatchesFormat(extension, "lossless"));
        Assert.Equal(lossy, LibraryAttributes.MatchesFormat(extension, "lossy"));
        Assert.False(LibraryAttributes.MatchesFormat(extension, "invalid"));
    }
}
