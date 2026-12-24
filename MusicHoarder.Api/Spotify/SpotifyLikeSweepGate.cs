namespace MusicHoarder.Api.Spotify;

/// <summary>
/// Held by a like mirror sweep, and by whatever hands a song's <see cref="Persistence.SpotifyLikeMirror"/> row
/// to another song. A sweep picks its songs first and stores what it saved for them later: a like moved in
/// between would leave that row behind, and the next sweep would save the like again.
/// </summary>
public sealed class SpotifyLikeSweepGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        return new Turn(_gate);
    }

    /// <summary>Null while a sweep runs, which can take minutes.</summary>
    public IDisposable? TryEnter() => _gate.Wait(0) ? new Turn(_gate) : null;

    private sealed class Turn(SemaphoreSlim gate) : IDisposable
    {
        private int _left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0) gate.Release();
        }
    }
}
