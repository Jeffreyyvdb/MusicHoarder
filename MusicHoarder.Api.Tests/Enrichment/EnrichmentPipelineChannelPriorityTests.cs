using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Tests.Enrichment;

public class EnrichmentPipelineChannelPriorityTests
{
    private static EnrichmentPipelineChannel NewChannel() =>
        new(new JobManager(), new EnrichmentProgressTracker());

    private static async Task<List<int>> TakeAsync(EnrichmentPipelineChannel channel, int count)
    {
        var taken = new List<int>(count);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var id in channel.ReadAllPrioritizedAsync(cts.Token))
        {
            taken.Add(id);
            if (taken.Count == count) break;
        }
        return taken;
    }

    [Fact]
    public async Task MidStreamPriorityEnqueue_JumpsAheadOfRemainingBacklog()
    {
        var channel = NewChannel();
        channel.EnqueueRange([1, 2, 3]);

        var taken = new List<int>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var id in channel.ReadAllPrioritizedAsync(cts.Token))
        {
            taken.Add(id);
            if (taken.Count == 1)
                channel.EnqueueRangePriority([99]); // import lands while the backlog drains
            if (taken.Count == 4) break;
        }

        Assert.Equal([1, 99, 2, 3], taken);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("/data/downloads", "/data/downloads/")]
    [InlineData("/data/downloads/", "/data/downloads/")]
    [InlineData("C:\\downloads\\", "C:/downloads/")]
    public void DownloadRootPrefix_NormalizesToTrailingSlashPrefix(string configured, string? expected)
    {
        var opts = new MusicEnricherOptions { DownloadDirectory = configured };
        Assert.Equal(expected, FingerprintBackgroundService.DownloadRootPrefix(opts));
    }

    // ── deduplication (issue #550) ──────────────────────────────────────────────────────

    [Fact]
    public async Task OverlappingSweeps_QueueEachSongOnce()
    {
        var (channel, tracker) = NewWithTracker();

        Assert.Equal(3, channel.EnqueueRange([1, 2, 3]));  // new-provider backfill
        Assert.Equal(1, channel.EnqueueRange([1, 2, 3, 4])); // pending backfill
        Assert.Equal(0, channel.EnqueueRange([2]));          // retry sweep

        Assert.Equal(4, channel.InFlight);
        Assert.Equal(4, channel.Waiting);
        Assert.Equal(4, tracker.GetCurrent()!.TotalTracks);
        Assert.Equal([1, 2, 3, 4], await TakeAsync(channel, 4));
        Assert.Equal(0, channel.Waiting);
    }

    [Fact]
    public async Task ResetCycle_ForgetsWaitingSongs_SoTheyCanBeQueuedAgain()
    {
        var channel = NewChannel();
        channel.EnqueueRange([1, 2]);
        channel.ResetCycle(cancelled: true);

        Assert.Equal(0, channel.Waiting);
        Assert.Equal(1, channel.EnqueueRange([1]));
        Assert.Equal([1], await TakeAsync(channel, 1));
    }

    private static (EnrichmentPipelineChannel, EnrichmentProgressTracker) NewWithTracker()
    {
        var tracker = new EnrichmentProgressTracker();
        return (new EnrichmentPipelineChannel(new JobManager(), tracker), tracker);
    }
}
