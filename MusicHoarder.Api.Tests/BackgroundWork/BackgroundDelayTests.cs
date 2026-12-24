using MusicHoarder.Api.BackgroundWork;

namespace MusicHoarder.Api.Tests.BackgroundWork;

public class BackgroundDelayTests
{
    [Fact]
    public async Task DelayAsync_returns_false_when_canceled_while_waiting()
    {
        using var cts = new CancellationTokenSource();
        var delayTask = BackgroundDelay.DelayAsync(TimeSpan.FromMinutes(5), cts.Token);

        cts.Cancel();

        Assert.False(await delayTask);
    }
}
