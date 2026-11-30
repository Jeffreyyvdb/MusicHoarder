using CsCheck;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Quality;

namespace MusicHoarder.Api.Tests.Quality;

public class VerdictSeverityPropertyTests
{
    private static readonly SongQualityVerdict[] BestToWorst =
        [SongQualityVerdict.Excellent, SongQualityVerdict.Good, SongQualityVerdict.Questionable, SongQualityVerdict.Wrong];

    private static readonly Gen<SongQualityVerdict> Verdict =
        Gen.OneOf(BestToWorst.Append(SongQualityVerdict.Ungradeable).ToArray());

    [Fact]
    [Trait("Regression", "011a3a64")]
    public void The_worst_of_a_set_holding_any_judgement_is_its_lowest_judgement_never_ungradeable()
    {
        Verdict.Array[1, 8].Where(vs => vs.Any(VerdictSeverity.IsJudgement)).Sample(verdicts =>
        {
            var expected = verdicts.Where(VerdictSeverity.IsJudgement).MaxBy(v => Array.IndexOf(BestToWorst, v));
            Assert.Equal(expected, VerdictSeverity.WorstOf(verdicts));
        });
    }
}
