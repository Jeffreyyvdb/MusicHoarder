using MusicHoarder.Api.BackgroundWork;

namespace MusicHoarder.Api.Tests.BackgroundWork;

public class BackgroundDelayTests
{
    [Fact]
    public async Task DelayAsync_returns_true_when_delay_completes()
    {
        var completed = await BackgroundDelay.DelayAsync(TimeSpan.FromMilliseconds(1), CancellationToken.None);

        Assert.True(completed);
    }

    [Fact]
    public async Task DelayAsync_returns_false_when_token_is_already_canceled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var completed = await BackgroundDelay.DelayAsync(TimeSpan.FromMinutes(5), cts.Token);

        Assert.False(completed);
    }

    [Fact]
    public async Task DelayAsync_returns_false_when_canceled_while_waiting()
    {
        using var cts = new CancellationTokenSource();
        var delayTask = BackgroundDelay.DelayAsync(TimeSpan.FromMinutes(5), cts.Token);

        cts.Cancel();

        Assert.False(await delayTask);
    }
}
