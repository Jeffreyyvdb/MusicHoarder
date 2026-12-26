using System.Threading.Channels;

namespace MusicHoarder.Api.Common;

/// <summary>An unbounded queue of song ids that skips an id already queued until it is marked processed.</summary>
public abstract class SongIdQueue
{
    private readonly Channel<int> _channel = Channel.CreateUnbounded<int>(
        new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });

    private readonly Lock _lock = new();
    private readonly HashSet<int> _queued = [];

    public ChannelReader<int> Reader => _channel.Reader;

    public void Enqueue(int songId) => EnqueueRange([songId]);

    public void EnqueueRange(IEnumerable<int> songIds)
    {
        List<int> toQueue;
        lock (_lock)
        {
            toQueue = songIds.Where(_queued.Add).ToList();
        }
        foreach (var id in toQueue)
            _channel.Writer.TryWrite(id);
    }

    /// <summary>Called once per dequeued id, so it can be enqueued again.</summary>
    public void MarkProcessed(int songId)
    {
        lock (_lock)
        {
            _queued.Remove(songId);
        }
    }
}
