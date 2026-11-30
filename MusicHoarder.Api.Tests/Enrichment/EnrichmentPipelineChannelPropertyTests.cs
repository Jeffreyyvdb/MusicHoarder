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

    [Fact]
    [Trait("Regression", "3d77c260")]
    public Task Each_waiting_song_is_queued_and_read_once_with_every_priority_song_ahead_of_the_rest() =>
        Gen.Select(Gen.Bool, Gen.Int[1, 6].Array[1, 4]).Array[1, 6].SampleAsync(async enqueues =>
        {
            var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
            foreach (var (priority, ids) in enqueues)
            {
                if (priority) channel.EnqueueRangePriority(ids);
                else channel.EnqueueRange(ids);
            }

            var everPriority = enqueues.Where(e => e.Item1).SelectMany(e => e.Item2).Distinct().ToList();
            var normalOnly = enqueues.SelectMany(e => e.Item2).Distinct().Except(everPriority).ToList();
            List<int> expected = [.. everPriority, .. normalOnly];
            Assert.Equal(expected.Count, channel.InFlight);

            var read = new List<int>();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await foreach (var id in channel.ReadAllPrioritizedAsync(cts.Token))
            {
                read.Add(id);
                if (read.Count == expected.Count) break;
            }

            Assert.Equal(expected, read);
            Assert.Equal(0, channel.Waiting);
        });
}
