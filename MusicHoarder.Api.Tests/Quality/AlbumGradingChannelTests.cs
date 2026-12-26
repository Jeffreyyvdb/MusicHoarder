using MusicHoarder.Api.Quality;

namespace MusicHoarder.Api.Tests.Quality;

// Same contract as QualityGradingChannelTests; this only pins the album progress total.
public class AlbumGradingChannelTests
{
    [Fact]
    public void ProgressTotal_CountsOnlyWhatWasQueued()
    {
        var tracker = new AlbumGradingProgressTracker();
        var channel = new AlbumGradingChannel(tracker);

        channel.EnqueueRange([1, 2], force: false);
        channel.EnqueueRange([1, 2, 3], force: false); // a second sweep: only 3 is new

        Assert.Equal(3, tracker.GetCurrent()!.Total);
    }
}
