using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Downloads;

/// <summary>
/// Bounds concurrent streaming ZIP downloads across the process so simultaneous lossless album or
/// playlist archives cannot exhaust disk I/O or memory.
/// </summary>
public sealed class ZipDownloadConcurrencyGate : IDisposable
{
    private readonly SemaphoreSlim _semaphore;

    public ZipDownloadConcurrencyGate(IOptions<MusicEnricherOptions> options)
        : this(Math.Max(1, options.Value.DownloadZipMaxConcurrency))
    {
    }

    internal ZipDownloadConcurrencyGate(int maxConcurrency)
    {
        var bounded = Math.Max(1, maxConcurrency);
        _semaphore = new SemaphoreSlim(bounded, bounded);
    }

    public async Task<IDisposable?> TryAcquireAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (!await _semaphore.WaitAsync(timeout, ct))
            return null;
        return new Releaser(_semaphore);
    }

    public void Dispose() => _semaphore.Dispose();

    private sealed class Releaser(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                semaphore.Release();
        }
    }
}
