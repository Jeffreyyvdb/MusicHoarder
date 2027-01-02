using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Import;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Download;

/// <summary>
/// Answers a claimed request from a file the instance already stores for another account
/// (<see cref="StoredTrackLookup"/>), instead of downloading it again. The requester gets a song row of
/// their own on the shared <see cref="AudioAsset"/>, tagged from their request.
/// <para>
/// The row's path is always the asset's content-store path. A file registered elsewhere (the source share,
/// an old library copy) is copied there first and hashed on the way, so the requester's song never depends
/// on a folder somebody else may change, and its path never shows one.
/// </para>
/// <para>
/// A file fetched from a YouTube link is only handed on while that video is open to everybody, which is asked
/// for the requester: the library owner's cookies may have opened a private one (<see cref="StoredFileSource"/>).
/// </para>
/// </summary>
public sealed class StoredTrackReuse(
    AudioAssetRegistry assetRegistry,
    DownloadedSongRows songRows,
    EnrichmentPipelineChannel enrichmentChannel,
    IYouTubeMetadataResolver youTube,
    IOptions<MusicEnricherOptions> options,
    ILogger<StoredTrackReuse> logger)
{
    private const int CopyBufferSize = 1024 * 1024;

    /// <summary>
    /// Gives <paramref name="ownerId"/> the stored files that match <paramref name="items"/>, all marked
    /// Downloading by the caller, and returns the items that no longer need a download. A second request
    /// that lands on a file this batch just gave them goes back to Pending: the next round finds the song
    /// in their library. An item whose files all turn out to be gone is left for the providers, and so is one
    /// whose files are all what the account <paramref name="reported"/> for its track, or may not be handed on.
    /// </summary>
    internal async Task<(HashSet<int> Settled, int Reused)> ReuseAsync(
        MusicHoarderDbContext db, Guid ownerId, IReadOnlyCollection<WishlistItem> items,
        IReadOnlyDictionary<int, ReportedSources> reported, CancellationToken ct)
    {
        var opts = options.Value;
        var settled = new HashSet<int>();
        var matches = await StoredTrackLookup.FindAsync(db, ownerId, items, opts, ct);
        var suspect = matches.Where(m => reported.ContainsKey(m.Key)).ToList();
        if (suspect.Count > 0)
        {
            var origins = await ReportedSources.OriginsAsync(
                db, [.. suspect.SelectMany(m => m.Value).Select(t => t.AssetId).Distinct()], ct);
            foreach (var (itemId, tracks) in suspect)
                tracks.RemoveAll(t => reported[itemId].Cover(t, origins[t.AssetId]));
        }
        if (matches.Count == 0)
            return (settled, 0);

        var sources = await StoredFileSource.FindAsync(db, [.. matches.SelectMany(m => m.Value)], opts, ct);
        // The video a request is pinned to may have been closed since the file was fetched.
        var pinned = items.Where(i => i.SourceUrl is not null).ToDictionary(i => i.Id, i => i.YouTubeVideoId);
        var openVideos = new ConcurrentDictionary<string, Lazy<Task<bool>>>(StringComparer.Ordinal);
        async Task<bool> MayHaveAsync(int itemId, StoredTrack track, CancellationToken token)
        {
            var source = sources[track.AssetId];
            if (!source.IsKnown)
                return false;
            foreach (var video in pinned.GetValueOrDefault(itemId) is { } link ? source.Videos.Append(link) : source.Videos)
            {
                if (!await openVideos.GetOrAdd(video, id => new(() => IsOpenToAsync(ownerId, id, token))).Value)
                    return false;
            }
            return true;
        }

        var stored = new ConcurrentDictionary<int, Lazy<Task<bool>>>();
        var chosen = new ConcurrentDictionary<int, StoredTrack>();
        var hasCover = new ConcurrentDictionary<int, bool>();
        await Parallel.ForEachAsync(
            matches,
            new ParallelOptions { MaxDegreeOfParallelism = opts.DownloadConcurrency, CancellationToken = ct },
            async (match, token) =>
            {
                foreach (var track in match.Value)
                {
                    if (!await MayHaveAsync(match.Key, track, token))
                        continue;
                    if (!await stored.GetOrAdd(track.AssetId, _ => new(() => EnsureStoredAsync(track, token))).Value)
                        continue;
                    hasCover.GetOrAdd(track.AssetId, _ => HasEmbeddedCover(PathOf(track), track.Container));
                    chosen[match.Key] = track;
                    return;
                }
            });
        if (chosen.IsEmpty)
            return (settled, 0);

        var added = new List<SongMetadata>();
        using (await AudioAssetRegistry.ClaimAsync(ct))
        {
            // Files are only deleted, and assets only purged, under the claim, so what is checked here
            // still holds when the rows are saved.
            var assetIds = chosen.Values.Select(t => t.AssetId).Distinct().ToList();
            var assets = await db.AudioAssets
                .Where(a => assetIds.Contains(a.Id) && a.PurgedAtUtc == null)
                .ToDictionaryAsync(a => a.Id, CancellationToken.None);
            var paths = chosen.Values.Select(PathOf).Distinct().ToList();
            var held = (await db.Songs
                    .IgnoreQueryFilters()
                    .Where(s => s.OwnerUserId == ownerId && s.DeletedAtUtc == null && paths.Contains(s.SourcePath))
                    .Select(s => s.SourcePath)
                    .ToListAsync(CancellationToken.None))
                .ToHashSet(StringComparer.Ordinal);
            var given = new HashSet<int>();
            var toPublish = new List<string>();
            var now = DateTime.UtcNow;

            foreach (var item in items)
            {
                if (!chosen.TryGetValue(item.Id, out var track))
                    continue;
                var path = PathOf(track);
                if (given.Contains(track.AssetId))
                {
                    item.Status = WishlistItemStatus.Pending;
                    item.UpdatedAtUtc = now;
                    settled.Add(item.Id);
                    continue;
                }
                var file = new FileInfo(File.Exists(path) ? path : DownloadPublication.HiddenPathFor(path));
                if (held.Contains(path) || !file.Exists || !assets.TryGetValue(track.AssetId, out var asset)
                    || AudioAssetRegistry.IsDeleteReserved(path))
                    continue;

                var song = await songRows.EnsureAsync(
                    db, ownerId, path, SongFor(item, track, path, hasCover[track.AssetId], file.LastWriteTimeUtc, now), CancellationToken.None,
                    reusedStoredFile: true);
                var isNew = db.Entry(song).State == EntityState.Added;
                assetRegistry.Link(song, asset, path, storageKnownPresent: true);
                song.AcquisitionIntent = WishlistDownloadProcessor.IntentWithLink(isNew ? null : song.AcquisitionIntent, item.Origin);

                item.Status = WishlistItemStatus.Downloaded;
                item.AttemptCount += 1;
                item.NextAttemptAtUtc = null;
                item.LastError = null;
                item.DownloadProvider = null;
                item.DownloadedFromPickedProvider = false;
                item.FallbackFromProvider = null;
                item.DownloadedSourceId = item.SourceUrl is null ? null : item.YouTubeVideoId;
                item.DownloadedFilePath = path;
                item.DownloadedSong = song;
                item.UpdatedAtUtc = now;

                given.Add(track.AssetId);
                settled.Add(item.Id);
                added.Add(song);
                if (file.FullName != Path.GetFullPath(path))
                    toPublish.Add(path);
            }
            await db.SaveChangesAsync(CancellationToken.None);

            // Saved first, as a download is: a scan that sees the file then sees whose it is, and a crash in
            // between leaves a parked file that RecoverParkedDownloadsAsync publishes for its saved item.
            foreach (var path in toPublish)
            {
                try
                {
                    DownloadPublication.Publish(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "Could not publish stored file {Path}", LogSanitizer.ForLog(path));
                }
            }
        }

        // The fingerprint came with the file, so the step that normally hands a new song on has nothing to do.
        enrichmentChannel.EnqueueRangePriority(
            added.Where(s => s.HasFingerprint && s.EnrichmentStatus == EnrichmentStatus.Pending).Select(s => s.Id));
        logger.LogInformation("Answered {Count} request(s) with files already stored", added.Count);
        return (settled, added.Count);
    }

    /// <summary>Whether <paramref name="requesterId"/> could open the video without the library owner's account.</summary>
    private async Task<bool> IsOpenToAsync(Guid requesterId, string videoId, CancellationToken ct) =>
        ImportUrlParser.IsYouTubeVideoId(videoId)
        && (await youTube.ProbeAsync(ImportUrlParser.YouTubeWatchUrl(videoId), requesterId, ct)).Ok;

    internal string PathOf(StoredTrack track) => assetRegistry.ContentPath(track.Sha256, track.Container);

    /// <summary>
    /// Makes sure the content store has the file, published or parked. A copy whose bytes are no longer the
    /// asset's is dropped, so a file changed outside the app is never handed on.
    /// </summary>
    internal async Task<bool> EnsureStoredAsync(StoredTrack track, CancellationToken ct)
    {
        var path = PathOf(track);
        if (File.Exists(path))
            return true;

        var staging = WishlistDownloadProcessor.StagingDirectory(options.Value);
        var staged = Path.Combine(staging, $"{Guid.NewGuid():N}.{track.Container}");
        try
        {
            Directory.CreateDirectory(staging);
            if (await CopyAndHashAsync(track.StoragePath, staged, ct) != track.Sha256)
            {
                logger.LogWarning("Stored file {Path} no longer has its registered bytes", LogSanitizer.ForLog(track.StoragePath));
                return false;
            }
            DownloadPublication.Park(staged, path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not copy stored file {Path}", LogSanitizer.ForLog(track.StoragePath));
            return false;
        }
        finally
        {
            try { File.Delete(staged); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Whether the stored file itself carries a cover. The other library's song may owe its cover to an image
    /// in its own album folder.
    /// </summary>
    internal static bool HasEmbeddedCover(string path, string container)
    {
        try
        {
            var stored = File.Exists(path) ? path : DownloadPublication.HiddenPathFor(path);
            using var file = TagLib.File.Create(
                new TagLib.File.LocalFileAbstraction(stored), $"taglib/{container}", TagLib.ReadStyle.None);
            return file.Tag.Pictures.Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TagLib.CorruptFileException or TagLib.UnsupportedFormatException)
        {
            return false;
        }
    }

    private static async Task<string> CopyAndHashAsync(string from, string to, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var source = new FileStream(
            from, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var target = new FileStream(
            to, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferSize, FileOptions.Asynchronous);
        var buffer = new byte[CopyBufferSize];
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    // Names come from the request alone, as DownloadTagWriter stamps them on a download: the file's own tags
    // may be another library's.
    private static SongMetadata SongFor(
        WishlistItem item, StoredTrack track, string path, bool hasCover, DateTime modifiedUtc, DateTime now) => new()
        {
            SourcePath = path,
            FileName = Path.GetFileName(path),
            Extension = Path.GetExtension(path),
            FileSizeBytes = track.SizeBytes,
            LastModifiedUtc = modifiedUtc,
            Artist = item.Artist,
            AlbumArtist = Metadata.ArtistCreditNormalizer.GetPrimaryArtist(item.Artist),
            Title = item.Title,
            Album = DownloadTagWriter.ResolveAlbum(item.Album, item.Title),
            Isrc = string.IsNullOrWhiteSpace(item.Isrc) ? null : item.Isrc,
            DurationMs = track.DurationMs,
            DurationSeconds = track.DurationSeconds ?? (track.DurationMs is { } ms ? (int)Math.Round(ms / 1000.0) : null),
            Bitrate = track.Bitrate,
            Fingerprint = track.Fingerprint,
            HasCoverArt = hasCover,
            IndexedAtUtc = now,
            AcquiredAtUtc = now,
        };
}
