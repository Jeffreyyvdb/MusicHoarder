using CsCheck;
using MusicHoarder.Api.Quality;

namespace MusicHoarder.Api.Tests.Quality;

public class QualityGradingChannelPropertyTests
{
    private enum Kind { Sweep, Take, Finish }

    [Fact]
    [Trait("Regression", "#174")]
    public void Repeated_sweeps_never_queue_a_song_that_is_already_waiting_or_being_graded()
    {
        var step = Gen.Select(Gen.Enum<Kind>(), Gen.Int[1, 6].Array[1, 5]);

        step.Array[1, 40].Sample(steps =>
        {
            var channel = new QualityGradingChannel(new QualityGradingProgressTracker());
            var grading = new List<int>();

            foreach (var (kind, ids) in steps)
            {
                switch (kind)
                {
                    case Kind.Sweep:
                        channel.EnqueueRange(ids, force: false);
                        break;
                    case Kind.Take when channel.Reader.TryRead(out var item):
                        grading.Add(item.SongId);
                        break;
                    case Kind.Finish when grading.Count > 0:
                        channel.MarkProcessed(grading[0]);
                        grading.RemoveAt(0);
                        break;
                }
            }

            var outstanding = new List<int>(grading);
            while (channel.Reader.TryRead(out var item))
                outstanding.Add(item.SongId);
            Assert.Equal(outstanding.Count, outstanding.Distinct().Count());
        });
    }
}
