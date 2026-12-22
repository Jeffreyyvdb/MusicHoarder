namespace MusicHoarder.Api.Audio;

/// <summary>
/// The decodes one <see cref="DecodePool"/> may have running at once, handed out first come, first served.
///
/// <para>
/// A listener needs the first seconds of a song at once and the rest much later, so when others are waiting
/// a decode takes turns (<see cref="DecodeSlot.YieldAsync"/>) instead of finishing first. Fifty songs started
/// together then all begin playing within a moment, where running them one after another would leave the
/// last ones waiting for more CPU time than a request has.
/// </para>
/// </summary>
public sealed class DecodeSlots(int count)
{
    /// <summary>
    /// Decodes that may sit paused between turns. Each is an ffmpeg process with some 17 MB in memory, so
    /// beyond this a decode keeps its slot until it is done.
    /// </summary>
    internal int MaxPaused { get; } = 2 * count;

    private readonly SemaphoreSlim free = new(count, count);
    private int waiting;
    private int paused;

    /// <summary>The right to run one decode, given back by disposing it, or null when none came free within <paramref name="wait"/>.</summary>
    public async Task<DecodeSlot?> TakeAsync(TimeSpan wait, CancellationToken ct) =>
        // Below zero could mean "for ever" to the semaphore.
        await WaitAsync(wait < TimeSpan.Zero ? TimeSpan.Zero : wait, ct) ? new DecodeSlot(this) : null;

    private async Task<bool> WaitAsync(TimeSpan wait, CancellationToken ct)
    {
        Interlocked.Increment(ref waiting);
        try { return await free.WaitAsync(wait, ct); }
        finally { Interlocked.Decrement(ref waiting); }
    }

    internal void Release() => free.Release();

    /// <summary>Lets the next in line have <paramref name="slot"/> and takes it back when its turn comes again.</summary>
    internal async Task YieldAsync(DecodeSlot slot, CancellationToken ct)
    {
        if (Volatile.Read(ref waiting) == 0)
            return;
        try
        {
            if (Interlocked.Increment(ref paused) > MaxPaused)
                return;
            slot.Dispose();
            await WaitAsync(Timeout.InfiniteTimeSpan, ct);
            slot.TakeBack();
        }
        finally
        {
            Interlocked.Decrement(ref paused);
        }
    }
}

/// <summary>Held by a running decode. Used by one thread at a time.</summary>
public sealed class DecodeSlot(DecodeSlots slots) : IDisposable
{
    private bool held = true;

    /// <summary>Pauses this decode for a turn when others are waiting. When this throws, the slot is no longer held.</summary>
    public Task YieldAsync(CancellationToken ct) => slots.YieldAsync(this, ct);

    internal void TakeBack() => held = true;

    public void Dispose()
    {
        if (!held)
            return;
        held = false;
        slots.Release();
    }
}
