using CsCheck;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Snapshots;

namespace MusicHoarder.Api.Tests.Snapshots;

public class SnapshotComparisonPropertyTests
{
    private static readonly Gen<SongQualityVerdict> Judgement = Gen.OneOf(
        SongQualityVerdict.Excellent, SongQualityVerdict.Good, SongQualityVerdict.Questionable, SongQualityVerdict.Wrong);

    private static readonly Gen<EnrichmentStatus> Status = Gen.OneOf(Enum.GetValues<EnrichmentStatus>());

    [Fact]
    [Trait("Regression", "011a3a64")]
    public void A_song_whose_grade_went_to_or_from_ungradeable_neither_improved_nor_regressed()
    {
        Gen.Select(Status, Judgement, Gen.Int[0, 100], Gen.Int[0, 100], Gen.Bool)
            .Sample((status, judged, judgedScore, blankScore, ungradeableFirst) =>
            {
                var blank = new SnapshotSongState(status, null, null, blankScore, SongQualityVerdict.Ungradeable);
                var graded = new SnapshotSongState(status, null, null, judgedScore, judged);
                var (from, to) = ungradeableFirst ? (blank, graded) : (graded, blank);

                Assert.Equal(SnapshotChangeKind.Unchanged, SnapshotComparison.Classify(from, to).Kind);
            });
    }
}
