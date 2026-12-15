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
}
