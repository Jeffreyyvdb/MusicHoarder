using MusicHoarder.Api.Common;
namespace MusicHoarder.Api.Spotify;

/// <summary>
/// Held by a like mirror sweep, by the liked songs import while it writes
/// <see cref="Persistence.SpotifyLikeMirror"/> rows, and by whatever hands a song's row to another song.
/// A sweep picks its songs first and stores what it saved for them later: a like moved in between would
/// leave that row behind, and the next sweep would save the like again.
/// </summary>
public sealed class SpotifyLikeSweepGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        return new SemaphoreRelease(_gate);
    }

    /// <summary>Null while a sweep runs, which can take minutes.</summary>
    public IDisposable? TryEnter() => _gate.Wait(0) ? new SemaphoreRelease(_gate) : null;
}
