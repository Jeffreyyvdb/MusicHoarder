using System.Web;
using Microsoft.Extensions.Caching.Memory;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Logging;

namespace MusicHoarder.Api.Catalog;

public interface ICatalogAudioResolver
{
    /// <summary>The cached stream for a Deezer track, or a fresh resolve. Concurrent callers share one resolve.</summary>
    /// <exception cref="CatalogResolveException">Nothing usable, or yt-dlp failed or is missing.</exception>
    Task<ResolvedAudio> ResolveAsync(string deezerId, CancellationToken ct);

    /// <summary>
    /// Starts resolving a track somebody may play next, and returns at once. Does nothing while other
    /// lookups are busy, so a guess never makes a listener wait: false then.
    /// </summary>
    bool Warm(string deezerId);

    /// <summary>Forgets <paramref name="staleUrl"/> if it is still the cached stream; a newer one stays.</summary>
    void Invalidate(string deezerId, string staleUrl);
}

/// <summary>Finds a track's video on YouTube, and that video's audio stream.</summary>
public interface ICatalogAudioLocator
{
    /// <summary>The video to play for <paramref name="track"/>, never one of <paramref name="rejected"/>.</summary>
    /// <exception cref="CatalogResolveException"/>
    Task<CatalogVideo> FindVideoAsync(DeezerCatalogTrack track, IReadOnlySet<string> rejected, CancellationToken ct);

    /// <exception cref="CatalogResolveException"/>
    Task<ResolvedAudio> OpenAsync(CatalogVideo video, CancellationToken ct);
}

/// <summary>
/// Deezer id to a playable YouTube stream, cached per id for as long as googlevideo's signed URL
/// lives. The video chosen for a track is stored, so only its first play searches; every resolve still
/// costs a yt-dlp extraction, so callers that arrive while one runs wait for it instead of starting
/// their own.
/// </summary>
public sealed class CatalogAudioResolver(
    IDeezerCatalogService deezer,
    ICatalogAudioLocator locator,
    ICatalogVideoStore videos,
    IMemoryCache cache,
    TimeProvider time,
    ILogger<CatalogAudioResolver> logger) : ICatalogAudioResolver
{
    private static readonly TimeSpan ResolveBudget = TimeSpan.FromSeconds(90);

    // Each resolve runs yt-dlp against YouTube, which also serves the wishlist downloads.
    internal const int YtDlpSlots = 3;
    private readonly SemaphoreSlim ytDlpSlots = new(YtDlpSlots);

    // Guards inflight and every Run's fields.
    private readonly Lock gate = new();
    private readonly Dictionary<string, Run> inflight = new(StringComparer.Ordinal);

    /// <summary>One shared resolve. While it waits for a slot it lasts only as long as somebody wants it.</summary>
    private sealed class Run
    {
        public Lazy<Task<ResolvedAudio>> Task { get; }
        public CancellationTokenSource Abandoned { get; } = new();
        public int Waiters { get; set; }

        /// <summary>At work, or about to be: the run releases the slot when it ends.</summary>
        public bool HasSlot { get; set; }

        public Run(Func<Run, Task<ResolvedAudio>> start) => Task = new Lazy<Task<ResolvedAudio>>(() => start(this));
    }

    public async Task<ResolvedAudio> ResolveAsync(string deezerId, CancellationToken ct)
    {
        if (cache.TryGetValue(CacheKey(deezerId), out ResolvedAudio? hit) && hit is not null)
            return hit;

        Run run;
        lock (gate)
        {
            run = GetOrAddRun(deezerId);
            run.Waiters++;
        }

        try
        {
            return await run.Task.Value.WaitAsync(ct);
        }
        finally
        {
            Leave(deezerId, run);
        }
    }

    public bool Warm(string deezerId)
    {
        if (cache.TryGetValue(CacheKey(deezerId), out ResolvedAudio? _))
            return true;

        Run run;
        lock (gate)
        {
            if (inflight.ContainsKey(deezerId))
                return true;
            // Taken here rather than by the run, so that guesses made at the same moment count each other.
            if (!ytDlpSlots.Wait(0))
                return false;
            // Always leaves a slot for a song somebody pressed play on.
            if (ytDlpSlots.CurrentCount == 0)
            {
                ytDlpSlots.Release();
                return false;
            }
            run = GetOrAddRun(deezerId);
            run.HasSlot = true;
        }

        _ = run.Task.Value;
        return true;
    }

    private Run GetOrAddRun(string deezerId)
    {
        if (inflight.TryGetValue(deezerId, out var run))
            return run;
        run = new Run(self => StartResolve(deezerId, self));
        inflight.Add(deezerId, run);
        return run;
    }

    /// <summary>
    /// A caller that leaves does not cancel a run at work: the next caller still wants its result. One that
    /// only waits for its turn is dropped with its last caller, or somebody skipping through songs would
    /// make everybody else wait for all of them.
    /// </summary>
    private void Leave(string deezerId, Run run)
    {
        lock (gate)
        {
            if (--run.Waiters > 0 || run.HasSlot || !IsCurrent(deezerId, run))
                return;
            inflight.Remove(deezerId);
        }
        run.Abandoned.Cancel();
    }

    private bool IsCurrent(string deezerId, Run run) => inflight.TryGetValue(deezerId, out var current) && ReferenceEquals(current, run);

    public void Invalidate(string deezerId, string staleUrl)
    {
        if (cache.TryGetValue(CacheKey(deezerId), out ResolvedAudio? hit) && hit?.StreamUrl == staleUrl)
            cache.Remove(CacheKey(deezerId));
    }

    private Task<ResolvedAudio> StartResolve(string deezerId, Run self)
    {
        var run = ResolveCoreAsync(deezerId, self);
        // Every waiter may have left before it fails; observe the fault so it is not reported unobserved.
        _ = run.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return run;
    }

    private async Task<ResolvedAudio> ResolveCoreAsync(string deezerId, Run run)
    {
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(run.Abandoned.Token);
            budget.CancelAfter(ResolveBudget);

            ResolvedAudio audio;
            bool hasSlot;
            lock (gate)
                hasSlot = run.HasSlot;
            if (!hasSlot)
                await ytDlpSlots.WaitAsync(budget.Token);
            try
            {
                lock (gate)
                    run.HasSlot = true;
                budget.Token.ThrowIfCancellationRequested();
                audio = await FindAndOpenAsync(deezerId, budget.Token);
            }
            finally
            {
                ytDlpSlots.Release();
            }

            var lifetime = AudioUrlExpiry.CacheLifetime(audio.StreamUrl, time.GetUtcNow());
            if (lifetime > TimeSpan.Zero)
                cache.Set(CacheKey(deezerId), audio, lifetime);

            logger.LogInformation("Resolved catalog track {DeezerId} to YouTube video {VideoId}", LogSanitizer.ForLog(deezerId), audio.YouTubeVideoId);
            return audio;
        }
        catch (OperationCanceledException)
        {
            throw new CatalogResolveException(CatalogResolveFailure.YtDlpFailed, "Finding the full song took too long.");
        }
        finally
        {
            lock (gate)
            {
                if (IsCurrent(deezerId, run))
                    inflight.Remove(deezerId);
            }
        }
    }

    /// <summary>Opens the stored video, or searches for one. A video that is gone is replaced once.</summary>
    private async Task<ResolvedAudio> FindAndOpenAsync(string deezerId, CancellationToken ct)
    {
        if (await videos.FindAsync(deezerId, ct) is not { } stored)
            return await SearchAndOpenAsync(deezerId, new HashSet<string>(), ct);

        try
        {
            return await locator.OpenAsync(stored, ct);
        }
        catch (CatalogResolveException ex) when (ex.Kind == CatalogResolveFailure.VideoGone)
        {
            logger.LogInformation("Video {VideoId} of catalog track {DeezerId} is gone; searching again", stored.Id, LogSanitizer.ForLog(deezerId));
            return await SearchAndOpenAsync(deezerId, new HashSet<string> { stored.Id }, ct);
        }
    }

    private async Task<ResolvedAudio> SearchAndOpenAsync(string deezerId, HashSet<string> rejected, CancellationToken ct)
    {
        var track = await LookUpAsync(deezerId, ct);
        while (true)
        {
            var video = await locator.FindVideoAsync(track, rejected, ct);
            try
            {
                var audio = await locator.OpenAsync(video, ct);
                await videos.SaveAsync(deezerId, video, ct);
                return audio;
            }
            // A song search can list an upload this server's country may not play.
            catch (CatalogResolveException ex) when (ex.Kind == CatalogResolveFailure.VideoGone && rejected.Count < 2 && rejected.Add(video.Id))
            {
                logger.LogInformation("Video {VideoId} cannot be played for catalog track {DeezerId}; trying another", video.Id, LogSanitizer.ForLog(deezerId));
            }
        }
    }

    private async Task<DeezerCatalogTrack> LookUpAsync(string deezerId, CancellationToken ct)
    {
        try
        {
            return await deezer.LookupByIdAsync(deezerId, ct)
                ?? throw new CatalogResolveException(CatalogResolveFailure.NotFound, "Deezer has no such track.");
        }
        // The Deezer client's own timeout surfaces as a cancellation that is not this run's budget.
        catch (Exception ex) when (ex is HttpRequestException or ProviderRateLimitedException or TimeoutException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Deezer lookup failed for catalog track {DeezerId}", LogSanitizer.ForLog(deezerId));
            throw new CatalogResolveException(CatalogResolveFailure.CatalogUnavailable, "Deezer could not be reached. Try again in a moment.");
        }
    }

    /// <summary>The track as the downloader's search rules take it.</summary>
    internal static DownloadRequest RequestFor(DeezerCatalogTrack track, IReadOnlySet<string> rejected) => new(
        track.Artist, track.Title, track.AlbumName, track.Isrc, track.DurationMs, DestinationDirectory: "",
        RejectedSourceIds: rejected);

    private static string CacheKey(string deezerId) => $"catalog_full:{deezerId}";
}

internal static class AudioUrlExpiry
{
    internal static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(1);
    internal static readonly TimeSpan SafetyMargin = TimeSpan.FromMinutes(2);
    // A signed URL without a readable expiry is still short-lived; this is a guess, not a promise.
    internal static readonly TimeSpan UnknownExpiryLifetime = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How long to keep a resolved URL: until shortly before its <c>expire=</c> epoch-seconds value,
    /// at most an hour. Zero when it is about to lapse, so it is not kept at all.
    /// </summary>
    internal static TimeSpan CacheLifetime(string url, DateTimeOffset now)
    {
        if (!TryReadExpiry(url, out var expiresAt))
            return UnknownExpiryLifetime;

        var left = expiresAt - now - SafetyMargin;
        if (left <= TimeSpan.Zero)
            return TimeSpan.Zero;
        return left < MaxLifetime ? left : MaxLifetime;
    }

    internal static bool TryReadExpiry(string url, out DateTimeOffset expiresAt)
    {
        expiresAt = default;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        var raw = HttpUtility.ParseQueryString(uri.Query)["expire"];
        if (!long.TryParse(raw, out var seconds) || seconds <= 0)
            return false;
        try
        {
            expiresAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }
}
