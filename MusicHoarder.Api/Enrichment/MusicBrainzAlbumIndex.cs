using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;
using MusicHoarder.Api.Matching;

namespace MusicHoarder.Api.Enrichment;

/// <summary>
/// Per-album MusicBrainz recording cache shared across sibling tracks of an album during enrichment.
/// <para>
/// MusicBrainz enforces a strict 1 req/s sliding window. When an album's first track matches via the
/// normal recording search, its <c>ReleaseId</c> is noted here (<see cref="NoteAlbumRelease"/>). When
/// a second track of the same album arrives, a single <c>release/{id}</c> lookup fetches every track's
/// recording metadata once and caches it in <see cref="IMemoryCache"/>, so tracks 3..N of the album
/// match locally with zero MusicBrainz HTTP requests. Loose singles (1 track per album) never trigger
/// an extra release lookup, and transient failures / 429 / 503 rate limits are never cached.
/// </para>
/// </summary>
public sealed class MusicBrainzAlbumIndex(
    IMusicBrainzWebService service,
    IMemoryCache cache,
    ILogger<MusicBrainzAlbumIndex> logger)
{
    internal static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(60);

    private readonly ConcurrentDictionary<string, Lazy<Task<IReadOnlyList<MusicBrainzRecording>?>>> _inFlight = new();

    /// <summary>
    /// Remember the MusicBrainz <paramref name="releaseId"/> that an automatic match discovered for
    /// <paramref name="album"/> by <paramref name="artist"/>, so sibling tracks can load its full
    /// tracklist in one request.
    /// </summary>
    public void NoteAlbumRelease(string? artist, string? album, string? releaseId)
    {
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(album) || string.IsNullOrWhiteSpace(releaseId))
            return;

        var relKey = ReleaseIdKey(artist, album);
        if (cache.TryGetValue(relKey, out string? existing) && !string.IsNullOrWhiteSpace(existing))
            return;

        cache.Set(relKey, releaseId.Trim(), new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = CacheTtl,
        });
    }

    /// <summary>
    /// Cached MusicBrainz recordings for <paramref name="album"/> by <paramref name="artist"/> when a
    /// sibling track has already identified its release, or empty when no release is known yet or the
    /// release lookup returned nothing. Propagates <see cref="ProviderRateLimitedException"/> without
    /// caching it.
    /// </summary>
    public async Task<IReadOnlyList<MusicBrainzRecording>> GetRecordingsAsync(
        string? artist, string? album, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(album))
            return [];

        var recsKey = RecordingsKey(artist, album);
        if (cache.TryGetValue(recsKey, out IReadOnlyList<MusicBrainzRecording>? cached) && cached is not null)
            return cached;

        if (!cache.TryGetValue(ReleaseIdKey(artist, album), out string? releaseId) || string.IsNullOrWhiteSpace(releaseId))
            return [];

        // Single-flight per album key: run the inner fetch uncancelled so one caller cancelling does
        // not fail sibling tracks waiting on the same release lookup; each caller stops via WaitAsync(ct),
        // and cleanup runs in LoadAsync's own finally so a cancelled caller never leaks a faulted
        // or completed Lazy<Task> in _inFlight.
        Lazy<Task<IReadOnlyList<MusicBrainzRecording>?>>? created = null;
        var load = _inFlight.GetOrAdd(recsKey, _ =>
        {
            created = new Lazy<Task<IReadOnlyList<MusicBrainzRecording>?>>(
                () => LoadAsync(recsKey, releaseId!, artist, album, created!));
            return created;
        });
        var task = load.Value;
        try
        {
            return await task.WaitAsync(ct) ?? [];
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Observe any subsequent fault on an abandoned fetch so it cannot surface as an
            // unobserved task exception when no other caller is awaiting it.
            _ = task.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
    }

    private async Task<IReadOnlyList<MusicBrainzRecording>?> LoadAsync(
        string recsKey,
        string releaseId,
        string artist,
        string album,
        Lazy<Task<IReadOnlyList<MusicBrainzRecording>?>> self)
    {
        try
        {
            var recordings = await service.LookupReleaseRecordingsAsync(releaseId, CancellationToken.None).ConfigureAwait(false);
            if (recordings is null)
                return null;

            cache.Set(recsKey, recordings, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = CacheTtl,
            });
            logger.LogInformation(
                "MusicBrainz release {ReleaseId} cached {Count} recording(s) for '{Album}' by {Artist}",
                releaseId, recordings.Count, album, artist);
            return recordings;
        }
        finally
        {
            _inFlight.TryRemove(new KeyValuePair<string, Lazy<Task<IReadOnlyList<MusicBrainzRecording>?>>>(recsKey, self));
        }
    }

    private static string ReleaseIdKey(string artist, string album) => $"mb_album_rel:{Fold(artist)}|{Fold(album)}";
    private static string RecordingsKey(string artist, string album) => $"mb_album_recs:{Fold(artist)}|{Fold(album)}";

    // A symbol-only name ("¥$") folds to nothing; keep it as written so two such names stay apart.
    private static string Fold(string value)
    {
        var folded = TitleNormalizer.NormalizeForSearch(value);
        return folded.Length > 0 ? folded : value.Trim().ToLowerInvariant();
    }
}
