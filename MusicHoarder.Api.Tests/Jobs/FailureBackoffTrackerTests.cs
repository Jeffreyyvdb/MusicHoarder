using MusicHoarder.Api.Jobs;

namespace MusicHoarder.Api.Tests.Jobs;

public class FailureBackoffTrackerTests
{
    [Fact]
    public void MarkFailed_BacksOffForExactlyTheWindow()
    {
        var sut = new FailureBackoffTracker();
        var before = DateTime.UtcNow;
        sut.MarkFailed(42, TimeSpan.FromMinutes(30));
        var after = DateTime.UtcNow;

        Assert.True(sut.IsBackingOff(42, before + TimeSpan.FromMinutes(29)));
        Assert.False(sut.IsBackingOff(42, after + TimeSpan.FromMinutes(30)));
    }

    [Fact]
    public void Prune_DropsOnlyExpiredEntries()
    {
        var sut = new FailureBackoffTracker();
        sut.MarkFailed(1, TimeSpan.FromMinutes(1));
        sut.MarkFailed(2, TimeSpan.FromHours(1));

        sut.Prune(DateTime.UtcNow + TimeSpan.FromMinutes(5));

        Assert.Equal(1, sut.Count);
        Assert.False(sut.IsBackingOff(1, DateTime.UtcNow));
        Assert.True(sut.IsBackingOff(2, DateTime.UtcNow));
    }
}
