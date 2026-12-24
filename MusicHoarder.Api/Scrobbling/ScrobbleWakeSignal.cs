using System.Threading.Channels;

namespace MusicHoarder.Api.Scrobbling;

/// <summary>
/// Coordinates non-blocking Now Playing dispatch and immediate wake-up of the scrobble outbox
/// delivery worker when a new outbox row is persisted.
/// </summary>
public sealed class ScrobbleWakeSignal
{
    private readonly SemaphoreSlim _outboxWake = new(0, 1);

    private readonly Channel<NowPlayingWorkItem> _nowPlayingChannel = Channel.CreateBounded<NowPlayingWorkItem>(
        new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

    public ChannelReader<NowPlayingWorkItem> NowPlayingReader => _nowPlayingChannel.Reader;

    public bool TryEnqueueNowPlaying(NowPlayingWorkItem item) => _nowPlayingChannel.Writer.TryWrite(item);

    /// <summary>Signals the outbox loop to sweep immediately without blocking the caller.</summary>
    public void WakeOutbox()
    {
        if (_outboxWake.CurrentCount == 0)
        {
            try
            {
                _outboxWake.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already signaled; coalesced.
            }
        }
    }

    public async Task WaitForWakeOrDelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await _outboxWake.WaitAsync(delay, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
    }
}
