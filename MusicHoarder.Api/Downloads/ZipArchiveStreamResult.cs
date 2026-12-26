using System.IO.Compression;
using Microsoft.Net.Http.Headers;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Downloads;

/// <summary>What a song's archive entry is found and named by. A null track number numbers it by position.</summary>
internal sealed record ZipSong(
    string? DestinationPath, string SourcePath, string FileName, string Extension, string? Title, string? Artist, int? TrackNumber);

/// <summary>One resolved audio file to stream into a ZIP archive under a sanitized entry name.</summary>
internal sealed record ZipTrackEntry(string EntryName, string FilePath, long ByteSize);

/// <summary>
/// Streams an uncompressed (Store mode) ZIP archive directly to <see cref="HttpResponse.Body"/>
/// without buffering the archive in memory or writing temporary ZIP files to disk.
/// </summary>
internal sealed class ZipArchiveStreamResult(
    string archiveFileName,
    IReadOnlyList<ZipTrackEntry> entries,
    ZipDownloadConcurrencyGate? gate = null,
    TimeSpan? acquireTimeout = null) : IResult
{
    private const int CopyBufferBytes = 64 * 1024;
    private static readonly TimeSpan DefaultAcquireTimeout = TimeSpan.FromSeconds(2);

    internal string ArchiveFileName => archiveFileName;
    internal IReadOnlyList<ZipTrackEntry> Entries => entries;

    /// <summary>
    /// The archive of the songs that still have an audio file, numbered in the given order, or a 404 when
    /// none has one and a 413 when they exceed the limits. <paramref name="collection"/> names the kind of
    /// list ("album", "playlist") in the 404's message.
    /// </summary>
    internal static IResult ForSongs(
        string archiveFileName,
        IEnumerable<ZipSong> songs,
        bool includeArtist,
        string collection,
        MusicEnricherOptions options,
        ZipDownloadConcurrencyGate? gate,
        bool preflight = false)
    {
        var entries = new List<ZipTrackEntry>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var song in songs)
        {
            if (SongsEndpoints.ResolveAudioFilePath(song.DestinationPath, song.SourcePath) is not { } filePath)
                continue;

            var fileInfo = new FileInfo(filePath);
            if (!fileInfo.Exists)
                continue;

            var ext = Path.GetExtension(filePath);
            if (string.IsNullOrWhiteSpace(ext))
                ext = song.Extension;

            var entryName = DownloadFilename.UniqueZipEntryName(
                entries.Count + 1,
                song.TrackNumber,
                song.Artist,
                song.Title,
                song.FileName,
                ext,
                includeArtist,
                usedNames);

            entries.Add(new ZipTrackEntry(entryName, filePath, fileInfo.Length));
        }

        if (entries.Count == 0)
            return Results.NotFound(new { message = $"No downloadable audio files found for this {collection}." });

        if (ValidateLimits(entries, options) is { } limitError)
            return limitError;

        if (preflight)
        {
            if (gate is not null && !gate.HasAvailableSlot())
                return BusyResult();

            long totalBytes = 0;
            foreach (var entry in entries)
                totalBytes += entry.ByteSize;

            return Results.Ok(new
            {
                fileName = archiveFileName,
                trackCount = entries.Count,
                byteSize = totalBytes,
            });
        }

        return new ZipArchiveStreamResult(archiveFileName, entries, gate);
    }

    internal static IResult BusyResult() => new ZipBusyResult();

    private sealed class ZipBusyResult : IResult, IStatusCodeHttpResult
    {
        public int? StatusCode => StatusCodes.Status503ServiceUnavailable;

        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.RetryAfter = "5";
            var busy = Results.Problem(
                detail: "Too many ZIP downloads are currently in progress. Please try again shortly.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
            return busy.ExecuteAsync(httpContext);
        }
    }

    /// <summary>
    /// Validates track count and total uncompressed byte limits before starting any response stream.
    /// Returns a 413 Payload Too Large result when a limit is exceeded, or null when within bounds.
    /// </summary>
    internal static IResult? ValidateLimits(IReadOnlyList<ZipTrackEntry> entries, MusicEnricherOptions options)
    {
        var maxTracks = Math.Max(1, options.DownloadZipMaxTracks);
        if (entries.Count > maxTracks)
        {
            return Results.Json(
                new
                {
                    error = "zip_track_limit_exceeded",
                    message = $"ZIP download exceeds the maximum of {maxTracks} tracks ({entries.Count} requested).",
                    maxTracks,
                    trackCount = entries.Count,
                },
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        var maxBytes = Math.Max(1024L * 1024L, options.DownloadZipMaxBytes);
        long totalBytes = 0;
        foreach (var entry in entries)
            totalBytes += entry.ByteSize;

        if (totalBytes > maxBytes)
        {
            var maxMb = Math.Round(maxBytes / (1024d * 1024d));
            var actualMb = Math.Round(totalBytes / (1024d * 1024d));
            return Results.Json(
                new
                {
                    error = "zip_size_limit_exceeded",
                    message = $"ZIP download exceeds the maximum size of {maxMb:0} MB ({actualMb:0} MB requested).",
                    maxBytes,
                    totalBytes,
                },
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        return null;
    }

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        var ct = httpContext.RequestAborted;
        IDisposable? lease = null;
        if (gate is not null)
        {
            lease = await gate.TryAcquireAsync(acquireTimeout ?? DefaultAcquireTimeout, ct);
            if (lease is null)
            {
                await BusyResult().ExecuteAsync(httpContext);
                return;
            }
        }

        try
        {
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = "application/zip";
            httpContext.Response.Headers.CacheControl = "no-store";

            var disposition = new ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName(archiveFileName);
            httpContext.Response.Headers.ContentDisposition = disposition.ToString();

            await using var archive = await ZipArchive.CreateAsync(
                httpContext.Response.Body,
                ZipArchiveMode.Create,
                leaveOpen: true,
                entryNameEncoding: null,
                cancellationToken: ct);

            foreach (var item in entries)
            {
                ct.ThrowIfCancellationRequested();

                var zipEntry = archive.CreateEntry(item.EntryName, CompressionLevel.NoCompression);
                await using var entryStream = await zipEntry.OpenAsync(ct);
                await using var fileStream = new FileStream(
                    item.FilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    CopyBufferBytes,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                await fileStream.CopyToAsync(entryStream, CopyBufferBytes, ct);
            }
        }
        finally
        {
            lease?.Dispose();
        }
    }
}
