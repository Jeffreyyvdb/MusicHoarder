using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Discover;

/// <summary>
/// Reads the Spotify Playlist Archive's GitHub repos over HTTP and keeps what it read in memory. The
/// rules over the files are <see cref="ArchiveFormat"/>'s.
/// </summary>
public sealed class SpotifyPlaylistArchiveClient(
    HttpClient http,
    IMemoryCache cache,
    IOptions<MusicEnricherOptions> options,
    ILogger<SpotifyPlaylistArchiveClient> logger) : ISpotifyPlaylistArchive
{
    private const string CatalogKey = "spotify_archive:catalog";
    private const string OEmbedUrl = "https://open.spotify.com/oembed?url=https://open.spotify.com/playlist/";
    // The limit counts JSON bytes after decompression.
    private const long MaxArchiveJsonBytes = 64 * 1024 * 1024;
    private static readonly TimeSpan FailureRetryAfter = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CoverTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan MissingCoverTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CoverTimeout = TimeSpan.FromSeconds(5);

    private readonly Lock catalogLock = new();
    private readonly SemaphoreSlim coverGate = new(6, 6);
    private Task<CatalogEntry>? inFlightCatalogLoad;

    /// <summary>The repos read when <see cref="MusicEnricherOptions.SpotifyPlaylistArchiveSources"/> is empty, oldest first.</summary>
    public static readonly string[] DefaultSources =
    [
        "https://raw.githubusercontent.com/mackorone/spotify-playlist-archive/main",
        "https://raw.githubusercontent.com/mackorone/spotify-playlist-archive-2/main",
    ];

    /// <param name="NewestFailedSource">
    /// Index (in <see cref="Sources"/>) of the newest source that could not be read this time, or -1. A
    /// playlist an older source supplied may have a fresher copy there, so its tracklist is not trusted.
    /// </param>
    private sealed record CatalogEntry(
        IReadOnlyDictionary<string, ArchivedPlaylist>? Playlists,
        ArchiveFormat.CatalogIndex? Index,
        int NewestFailedSource);

    private abstract record SourceRead
    {
        public sealed record Read(IReadOnlyList<ArchivedPlaylist> Playlists) : SourceRead;
        public sealed record Gone : SourceRead;
        public sealed record Failed : SourceRead;
    }

    private sealed record CoverEntry(string? Url);

    public async Task<IReadOnlyList<ArchivedPlaylist>?> BrowseAsync(string? search, int limit, CancellationToken ct)
    {
        var index = (await LoadCatalogAsync(ct)).Index;
        return index?.Search(search, limit);
    }

    public async Task<ArchivedPlaylist?> FindAsync(string playlistId, CancellationToken ct)
    {
        if (!ArchiveFormat.IsSpotifyId(playlistId))
            return null;
        var catalog = (await LoadCatalogAsync(ct)).Playlists;
        return catalog is not null && catalog.TryGetValue(playlistId, out var playlist) ? playlist : null;
    }

    public async Task<ArchivedPlaylistTracks?> GetTracksAsync(string playlistId, CancellationToken ct)
    {
        if (!ArchiveFormat.IsSpotifyId(playlistId))
            return null;
        var entry = await LoadCatalogAsync(ct);
        if (entry.Playlists is null || !entry.Playlists.TryGetValue(playlistId, out var playlist))
            return null;
        // A subscription would wishlist the stale copy's tracks and record them as the playlist's current list.
        if (Array.IndexOf(Sources(), playlist.SourceBaseUrl) < entry.NewestFailedSource)
            return null;

        var cacheKey = $"spotify_archive:tracks:{playlist.Id}:{playlist.SnapshotId}";
        if (cache.TryGetValue(cacheKey, out IReadOnlyList<ArchivedTrack>? cached) && cached is not null)
            return new ArchivedPlaylistTracks(playlist, cached);

        // Only the source whose snapshot the catalog holds: an older repo's copy can be months stale, and a
        // subscription would wishlist tracks that left the playlist long ago and record them as current.
        var tracks = await TryFetchTracksAsync(playlist.SourceBaseUrl, playlist.Id, ct);
        if (tracks is null)
            return null;

        cache.Set(cacheKey, tracks, CacheTtl());
        return new ArchivedPlaylistTracks(playlist, tracks);
    }

    public async Task<string?> GetCoverUrlAsync(string playlistId, CancellationToken ct)
    {
        if (!ArchiveFormat.IsSpotifyId(playlistId))
            return null;

        var cacheKey = $"spotify_archive:cover:{playlistId}";
        if (cache.TryGetValue(cacheKey, out CoverEntry? cached) && cached is not null)
            return cached.Url;

        await coverGate.WaitAsync(ct);
        try
        {
            // The page asks again for a cover that was late, so another caller may have found it while
            // this one waited its turn.
            if (cache.TryGetValue(cacheKey, out cached) && cached is not null)
                return cached.Url;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(CoverTimeout);
            var url = await FetchCoverAsync(playlistId, timeout.Token, ct);
            // A lookup that failed never replaces one that ran beside it and found the cover.
            if (url is null && cache.TryGetValue(cacheKey, out cached) && cached is not null)
                return cached.Url;
            cache.Set(cacheKey, new CoverEntry(url), url is null ? MissingCoverTtl : CoverTtl);
            return url;
        }
        finally
        {
            coverGate.Release();
        }
    }

    private async Task<string?> FetchCoverAsync(string playlistId, CancellationToken attempt, CancellationToken caller)
    {
        try
        {
            using var response = await http.GetAsync($"{OEmbedUrl}{playlistId}", attempt);
            if (!response.IsSuccessStatusCode)
                return null;
            await using var body = await response.Content.ReadAsStreamAsync(attempt);
            using var doc = await JsonDocument.ParseAsync(body, cancellationToken: attempt);
            return doc.RootElement.TryGetProperty("thumbnail_url", out var thumbnail)
                && thumbnail.ValueKind == JsonValueKind.String
                && Uri.TryCreate(thumbnail.GetString(), UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps
                    ? uri.ToString()
                    : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException && !caller.IsCancellationRequested)
        {
            logger.LogDebug(ex, "No Spotify oEmbed cover for playlist {PlaylistId}", playlistId);
            return null;
        }
    }

    private async Task<IReadOnlyList<ArchivedTrack>?> TryFetchTracksAsync(string baseUrl, string playlistId, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(DownloadDeadline);
        try
        {
            using var response = await http.GetAsync(
                $"{baseUrl}/playlists/pretty/{playlistId}.json",
                HttpCompletionOption.ResponseHeadersRead,
                deadline.Token);
            if (!response.IsSuccessStatusCode)
                return null;
            await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
            return await ArchiveFormat.ParseTracksAsync(new BoundedReadStream(body, MaxArchiveJsonBytes), deadline.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read playlist {PlaylistId} from archive source {Source}", playlistId, baseUrl);
            return null;
        }
    }

    private static readonly TimeSpan DownloadDeadline = TimeSpan.FromMinutes(2);

    private Task<CatalogEntry> LoadCatalogAsync(CancellationToken ct)
    {
        if (cache.TryGetValue(CatalogKey, out CatalogEntry? cached) && cached is not null)
            return Task.FromResult(cached);

        ct.ThrowIfCancellationRequested();

        Task<CatalogEntry> load;
        TaskCompletionSource<CatalogEntry>? owner = null;
        lock (catalogLock)
        {
            if (cache.TryGetValue(CatalogKey, out cached) && cached is not null)
                return Task.FromResult(cached);

            if (inFlightCatalogLoad is not null)
            {
                load = inFlightCatalogLoad;
            }
            else
            {
                owner = new TaskCompletionSource<CatalogEntry>(TaskCreationOptions.RunContinuationsAsynchronously);
                inFlightCatalogLoad = load = owner.Task;
            }
        }

        if (owner is not null)
            _ = RunCatalogRefreshAsync(owner);

        return load.WaitAsync(ct);
    }

    private async Task RunCatalogRefreshAsync(TaskCompletionSource<CatalogEntry> completion)
    {
        try
        {
            var entry = await FetchCatalogAsync();
            ClearInFlightCatalogLoad(completion.Task);
            completion.TrySetResult(entry);
        }
        catch (Exception ex)
        {
            ClearInFlightCatalogLoad(completion.Task);
            completion.TrySetException(ex);
            // Observe the faulted task so if all callers cancelled via WaitAsync(ct), GC will not raise UnobservedTaskException.
            _ = completion.Task.Exception;
        }
    }

    private void ClearInFlightCatalogLoad(Task<CatalogEntry> task)
    {
        lock (catalogLock)
        {
            if (ReferenceEquals(inFlightCatalogLoad, task))
                inFlightCatalogLoad = null;
        }
    }

    private async Task<CatalogEntry> FetchCatalogAsync()
    {
        var sources = Sources();
        // The client's own timeout ends at the headers, so a body that stalls needs this one: every caller
        // waits for this one load.
        using var deadline = new CancellationTokenSource(DownloadDeadline);
        var reads = await Task.WhenAll(sources.Select(source => TryFetchMetadataAsync(source, deadline.Token)));
        var parsed = new List<IReadOnlyList<ArchivedPlaylist>>(sources.Length);
        var newestFailed = -1;
        for (var i = 0; i < reads.Length; i++)
        {
            switch (reads[i])
            {
                case SourceRead.Read read: parsed.Add(read.Playlists); break;
                case SourceRead.Failed: newestFailed = i; break;
            }
        }

        CatalogEntry entry;
        if (parsed.Count == 0 && newestFailed >= 0)
        {
            entry = new CatalogEntry(null, null, newestFailed);
        }
        else
        {
            var merged = ArchiveFormat.Merge(parsed);
            entry = new CatalogEntry(merged, ArchiveFormat.CatalogIndex.Build(merged.Values), newestFailed);
        }
        cache.Set(CatalogKey, entry, newestFailed >= 0 ? FailureRetryAfter : CacheTtl());
        return entry;
    }

    private async Task<SourceRead> TryFetchMetadataAsync(string baseUrl, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(
                $"{baseUrl}/playlists/metadata/metadata-full.json.br",
                HttpCompletionOption.ResponseHeadersRead,
                ct);
            // A repo that was deleted or renamed answers 404 for good: it holds nothing, which is not a failure
            // worth retrying every minute.
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                logger.LogWarning("Spotify playlist archive source {Source} has no metadata file (404); skipping it", baseUrl);
                return new SourceRead.Gone();
            }
            response.EnsureSuccessStatusCode();
            await using var compressed = await response.Content.ReadAsStreamAsync(ct);
            await using var json = new BrotliStream(compressed, CompressionMode.Decompress);
            return new SourceRead.Read(await ArchiveFormat.ParseMetadataAsync(
                new BoundedReadStream(json, MaxArchiveJsonBytes), baseUrl, ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidDataException or OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read the Spotify playlist archive source {Source}", baseUrl);
            return new SourceRead.Failed();
        }
    }

    private string[] Sources() =>
        (options.Value.SpotifyPlaylistArchiveSources is { Length: > 0 } configured ? configured : DefaultSources)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().TrimEnd('/'))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private TimeSpan CacheTtl() => TimeSpan.FromMinutes(Math.Max(1, options.Value.SpotifyPlaylistArchiveCacheMinutes));

    /// <summary>
    /// Limits reads to <paramref name="maxBytes"/> plus one byte to detect excess data.
    /// A <see cref="JsonException"/> makes both fetch paths treat the file as unreadable.
    /// </summary>
    private sealed class BoundedReadStream(Stream inner, long maxBytes) : Stream
    {
        private long read;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            Count(inner.Read(buffer, offset, (int)Math.Min(count, maxBytes - read + 1)));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, maxBytes - read + 1)], cancellationToken));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Count(int bytes)
        {
            read += bytes;
            return read <= maxBytes
                ? bytes
                : throw new JsonException($"The archive file holds more than {maxBytes} bytes of JSON.");
        }
    }
}
