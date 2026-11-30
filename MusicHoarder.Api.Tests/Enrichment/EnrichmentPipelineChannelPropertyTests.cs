using CsCheck;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Jobs;

namespace MusicHoarder.Api.Tests.Enrichment;

public class EnrichmentPipelineChannelPropertyTests
{
    private enum Ending { LastSongProcessed, ResetUncancelled, Cancelled }

    private static readonly Gen<int[][]> Batches = Gen.Int[1, 15].Array[1, 6].Array[1, 4];

    [Fact]
    [Trait("Regression", "#123")]
    public void A_build_starts_exactly_once_when_an_enrich_cycle_finishes_and_never_when_it_is_cancelled()
    {
        Gen.Select(Batches, Gen.OneOf(Ending.LastSongProcessed, Ending.ResetUncancelled, Ending.Cancelled))
            .Sample((batches, ending) =>
            {
                var jobs = new JobManager();
                var channel = new EnrichmentPipelineChannel(jobs, new EnrichmentProgressTracker());
                foreach (var batch in batches)
                    channel.EnqueueRange(batch, label: "Manual enrich");

                for (var left = channel.InFlight; left > 1; left--)
                {
                    channel.MarkProcessed();
                    Assert.Equal("Idle", jobs.GetStepSnapshot(JobType.Build).Status);
                }

                switch (ending)
                {
                    case Ending.LastSongProcessed: channel.MarkProcessed(); break;
                    case Ending.ResetUncancelled: channel.ResetCycle(cancelled: false); break;
                    case Ending.Cancelled: channel.ResetCycle(cancelled: true); break;
                }

                var triggers = 0;
                while (jobs.BuildTriggers.TryRead(out _))
                    triggers++;
                var built = ending != Ending.Cancelled;
                Assert.Equal(built ? "Running" : "Idle", jobs.GetStepSnapshot(JobType.Build).Status);
                Assert.Equal(built ? 1 : 0, triggers);
            });
    }
}
