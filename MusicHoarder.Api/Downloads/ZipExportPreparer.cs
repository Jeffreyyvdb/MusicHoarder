using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Downloads;

/// <summary>
/// Prepares streaming ZIP downloads asynchronously: acquires the <see cref="ZipDownloadConcurrencyGate"/>
/// before touching disk, offloads single-stat track resolution through <see cref="SongsEndpoints.RunMediaIoAsync"/>,
/// enforces track/byte limits incrementally, and transfers the concurrency lease to
/// <see cref="ZipArchiveStreamResult"/> on success.
/// </summary>
internal static class ZipExportPreparer
{
    internal static async Task<IResult> PrepareAsync(
        string archiveFileName,
        IEnumerable<ZipSong> songs,
        bool includeArtist,
        string collection,
        MusicEnricherOptions options,
        ZipDownloadConcurrencyGate? gate,
        CancellationToken ct,
        TimeSpan? acquireTimeout = null,
        Func<string?, string?, FileInfo?>? resolveFileInfo = null,
        bool preflight = false)
    {
        IDisposable? lease = null;
        if (gate is not null)
        {
            if (preflight)
            {
                if (!gate.HasAvailableSlot())
                    return ZipBusyResult.Instance;
            }
            else
            {
                lease = await gate.TryAcquireAsync(acquireTimeout ?? ZipArchiveStreamResult.DefaultAcquireTimeout, ct);
                if (lease is null)
                    return ZipBusyResult.Instance;
            }
        }

        var transferLease = false;
        try
        {
            var resolver = resolveFileInfo ?? SongsEndpoints.ResolveAudioFileInfo;
            var maxTracks = Math.Max(1, options.DownloadZipMaxTracks);
            var maxBytes = Math.Max(1024L * 1024L, options.DownloadZipMaxBytes);
            var entries = new List<ZipTrackEntry>();
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long totalBytes = 0;

            foreach (var song in songs)
            {
                ct.ThrowIfCancellationRequested();

                var fileInfo = await SongsEndpoints.RunMediaIoAsync(
                    () => resolver(song.DestinationPath, song.SourcePath),
                    ct);
                if (fileInfo is null)
                    continue;

                var resolvedCount = entries.Count + 1;
                if (resolvedCount > maxTracks)
                    return ZipArchiveStreamResult.TrackLimitExceeded(maxTracks, resolvedCount);

                var fileLength = fileInfo.Length;
                totalBytes += fileLength;
                if (totalBytes > maxBytes)
                    return ZipArchiveStreamResult.SizeLimitExceeded(maxBytes, totalBytes);

                var filePath = fileInfo.FullName;
                var ext = Path.GetExtension(filePath);
                if (string.IsNullOrWhiteSpace(ext))
                    ext = song.Extension;

                var entryName = DownloadFilename.UniqueZipEntryName(
                    resolvedCount,
                    song.TrackNumber,
                    song.Artist,
                    song.Title,
                    song.FileName,
                    ext,
                    includeArtist,
                    usedNames);

                entries.Add(new ZipTrackEntry(entryName, filePath, fileLength));
            }

            if (entries.Count == 0)
                return Results.NotFound(new { message = $"No downloadable audio files found for this {collection}." });

            if (preflight)
            {
                return Results.Ok(new
                {
                    fileName = archiveFileName,
                    trackCount = entries.Count,
                    byteSize = totalBytes,
                });
            }

            var result = ZipArchiveStreamResult.WithAcquiredLease(archiveFileName, entries, lease);
            transferLease = true;
            return result;
        }
        finally
        {
            if (!transferLease)
                lease?.Dispose();
        }
    }
}
