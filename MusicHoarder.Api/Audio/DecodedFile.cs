using Microsoft.Win32.SafeHandles;

namespace MusicHoarder.Api.Audio;

/// <summary>
/// PCM on disk that one decode appends to while any number of readers follow it. The file is deleted
/// when this is disposed.
/// </summary>
/// <param name="startByte">Where in the song's PCM the file begins: 0, or the point a listener seeked to.</param>
/// <param name="capacity">Bytes from there to the end of the song: the most the file may hold.</param>
internal sealed class DecodedFile(string file, long startByte, long capacity) : IDisposable
{
    // One handle for the file's whole life, so readers never reopen it by name.
    private readonly SafeFileHandle handle = File.OpenHandle(
        file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete,
        FileOptions.Asynchronous | FileOptions.DeleteOnClose);
    private readonly Lock sync = new();
    private long written;
    private bool ended;
    private TaskCompletionSource? grown;

    public long StartByte => startByte;
    public long Capacity => capacity;

    public long Written
    {
        get { lock (sync) return written; }
    }

    /// <summary>What a decode does in one turn when others are waiting: half a minute of audio, about a tenth of a second's work.</summary>
    internal const long TurnBytes = 30 * WavStreamResult.SampleRate * WavStreamResult.BlockAlign;

    /// <summary>Copies <paramref name="pcm"/>, decoded with <paramref name="slot"/>, in until it ends or the file is full.</summary>
    public async Task FillAsync(Stream pcm, DecodeSlot slot, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var turnEnd = TurnBytes;
        for (var at = 0L; at < capacity;)
        {
            var read = await pcm.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, capacity - at)), ct);
            if (read == 0)
                return;
            await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), at, ct);
            at += read;
            Publish(at, end: false);
            if (at >= turnEnd)
            {
                await slot.YieldAsync(ct);
                turnEnd = at + TurnBytes;
            }
        }
    }

    /// <summary>Nothing more is coming: a reader past the last byte gets the end of the stream.</summary>
    public void End() => Publish(Written, end: true);

    private void Publish(long length, bool end)
    {
        TaskCompletionSource? waiting;
        lock (sync)
        {
            written = length;
            ended |= end;
            (waiting, grown) = (grown, null);
        }
        waiting?.SetResult();
    }

    /// <summary>
    /// Reads from <paramref name="songByte"/> of the song's PCM, waiting for the decode to get there.
    /// Returns 0 past the end of an ended file.
    /// </summary>
    public async ValueTask<int> ReadAsync(long songByte, Memory<byte> buffer, CancellationToken ct)
    {
        var at = songByte - startByte;
        while (true)
        {
            long available;
            Task more;
            lock (sync)
            {
                available = written - at;
                if (available <= 0 && ended)
                    return 0;
                more = available > 0
                    ? Task.CompletedTask
                    : (grown ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            if (available > 0)
                return await RandomAccess.ReadAsync(handle, buffer[..(int)Math.Min(buffer.Length, available)], at, ct);
            await more.WaitAsync(ct);
        }
    }

    public void Dispose() => handle.Dispose();
}
