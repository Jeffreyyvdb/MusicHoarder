using System.Threading.Channels;

namespace MusicHoarder.Api.BackgroundWork;

/// <summary>
/// Cancellation-safe delay helper for background services waiting between sweeps or settling on startup.
/// </summary>
internal static class BackgroundDelay
{
    /// <summary>
    /// Awaits <see cref="Task.Delay(TimeSpan, CancellationToken)"/> and returns <c>true</c> when the delay
    /// completes, or <c>false</c> when <paramref name="ct"/> is canceled.
    /// </summary>
    public static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Returns when <paramref name="triggers"/> has something to read, after <paramref name="idle"/>, or
    /// when <paramref name="ct"/> is canceled. Ends the wait that lost: a channel keeps every waiter until
    /// something is written.
    /// </summary>
    public static async Task WaitForTriggerAsync<T>(ChannelReader<T> triggers, TimeSpan idle, CancellationToken ct)
    {
        using var waits = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await Task.WhenAny(triggers.WaitToReadAsync(waits.Token).AsTask(), Task.Delay(idle, waits.Token));
        await waits.CancelAsync();
    }
}
