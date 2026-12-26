using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Quality;

namespace MusicHoarder.Api.Tests.Quality;

public class VerdictSeverityTests
{
    [Fact]
    public void WorstFirstRank_OrdersBySeverityNotEnumValue_UngradeableLast()
    {
        var ordered = Enum.GetValues<SongQualityVerdict>().OrderBy(VerdictSeverity.WorstFirstRank);

        Assert.Equal(
            [
                SongQualityVerdict.Wrong,
                SongQualityVerdict.Questionable,
                SongQualityVerdict.Good,
                SongQualityVerdict.Excellent,
                SongQualityVerdict.Ungradeable,
            ],
            ordered);
    }

    [Theory]
    [InlineData(SongQualityVerdict.Wrong, true)]
    [InlineData(SongQualityVerdict.Questionable, true)]
    [InlineData(SongQualityVerdict.Good, false)]
    [InlineData(SongQualityVerdict.Excellent, false)]
    [InlineData(SongQualityVerdict.Ungradeable, false)]
    public void IsAiFlagged_IsWrongOrQuestionable(SongQualityVerdict verdict, bool expected)
    {
        Assert.Equal(expected, VerdictSeverity.IsAiFlagged(verdict));
    }
}
