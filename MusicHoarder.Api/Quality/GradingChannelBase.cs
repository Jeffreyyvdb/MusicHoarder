using System.Threading.Channels;

namespace MusicHoarder.Api.Quality;

/// <summary>
/// Shared unbounded work queue for grading pipelines (<see cref="QualityGradingChannel"/>,
/// <see cref="AlbumGradingChannel"/>). Deduplicates queued/in-flight ids so periodic auto-sweeps
/// don't flood the channel, while still allowing forced manual runs through, and drives the
/// associated <see cref="QualityGradingProgressTracker"/> cycle lifecycle.
/// </summary>
public abstract class GradingChannelBase<TItem>(
    QualityGradingProgressTracker progressTracker,
    Func<int, bool, TItem> createItem)
{
    private readonly Channel<TItem> _channel = Channel.CreateUnbounded<TItem>(
        new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });

    private readonly object _lock = new();

    /// <summary>Entity ids currently queued or in flight, so the auto-sweep doesn't re-enqueue work it
    /// already handed off every <c>IdleDelaySeconds</c> (which floods the channel and the API).</summary>
    private readonly HashSet<int> _queued = [];
    private int _inFlight;
    private Guid _runId;

    public ChannelReader<TItem> Reader => _channel.Reader;

    public void Enqueue(int id, bool force) => EnqueueRange([id], force);

    public void EnqueueRange(IEnumerable<int> ids, bool force)
    {
        var list = ids as ICollection<int> ?? ids.ToList();
        if (list.Count == 0) return;

        List<int> toQueue;
        lock (_lock)
        {
            // Drop ids already queued/in-flight — but a forced (manual "grade now") request always
            // runs, even if a background sweep already queued the item.
            toQueue = new List<int>(list.Count);
            foreach (var id in list)
                if (_queued.Add(id) || force)
                    toQueue.Add(id);

            if (toQueue.Count == 0) return;

            if (_inFlight == 0)
            {
                _runId = Guid.NewGuid();
                progressTracker.StartCycle(_runId, toQueue.Count);
            }
            else
            {
                progressTracker.AddToTotal(toQueue.Count);
            }
            _inFlight += toQueue.Count;
        }

        foreach (var id in toQueue)
            _channel.Writer.TryWrite(createItem(id, force));
    }

    /// <summary>
    /// Called once per dequeued item, regardless of outcome. Returns <c>true</c> exactly on the call
    /// that drains the last in-flight item (the run→idle edge), so the caller can react to a grading
    /// run completing (e.g. capture a timeline snapshot).
    /// </summary>
    public bool MarkProcessed(int id)
    {
        lock (_lock)
        {
            _queued.Remove(id);
            if (_inFlight == 0) return false;
            _inFlight--;
            if (_inFlight == 0)
            {
                progressTracker.CompleteCycle(_runId);
                _runId = Guid.Empty;
                return true;
            }
            return false;
        }
    }
}
