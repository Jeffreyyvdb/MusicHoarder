using System.IO.Compression;
using Microsoft.Net.Http.Headers;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Downloads;

/// <summary>What a song's archive entry is found and named by. A null track number numbers it by position.</summary>
internal sealed record ZipSong(
    string? DestinationPath, string SourcePath, string FileName, string Extension, string? Title, string? Artist, int? TrackNumber);

/// <summary>One resolved audio file to stream into a ZIP archive under a sanitized entry name.</summary>
internal sealed record ZipTrackEntry(string EntryName, string FilePath, long ByteSize);

/// <summary>
/// Returns 503 Service Unavailable with <c>Retry-After: 5</c> when all concurrent ZIP download slots
/// are currently in use.
/// </summary>
internal sealed class ZipBusyResult : IResult, IStatusCodeHttpResult
{
    internal static readonly ZipBusyResult Instance = new();
    internal const string RetryAfterSeconds = "5";
    internal const string ProblemDetail =
        "Too many ZIP downloads are currently in progress. Please try again shortly.";

    public int? StatusCode => StatusCodes.Status503ServiceUnavailable;

    public Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.Headers.RetryAfter = RetryAfterSeconds;
        var busy = Results.Problem(
            detail: ProblemDetail,
            statusCode: StatusCodes.Status503ServiceUnavailable);
        return busy.ExecuteAsync(httpContext);
    }
}

/// <summary>
/// Streams an uncompressed (Store mode) ZIP archive directly to <see cref="HttpResponse.Body"/>
/// without buffering the archive in memory or writing temporary ZIP files to disk.
/// </summary>
internal sealed class ZipArchiveStreamResult : IResult
{
    private const int CopyBufferBytes = 64 * 1024;
    internal static readonly TimeSpan DefaultAcquireTimeout = TimeSpan.FromSeconds(2);

    private readonly string _archiveFileName;
    private readonly IReadOnlyList<ZipTrackEntry> _entries;
    private readonly ZipDownloadConcurrencyGate? _gate;
    private readonly TimeSpan? _acquireTimeout;
    private IDisposable? _acquiredLease;

    internal ZipArchiveStreamResult(
        string archiveFileName,
        IReadOnlyList<ZipTrackEntry> entries,
        ZipDownloadConcurrencyGate? gate = null,
        TimeSpan? acquireTimeout = null)
    {
        _archiveFileName = archiveFileName;
        _entries = entries;
        _gate = gate;
        _acquireTimeout = acquireTimeout;
    }

    private ZipArchiveStreamResult(
        string archiveFileName,
        IReadOnlyList<ZipTrackEntry> entries,
        IDisposable? acquiredLease)
    {
        _archiveFileName = archiveFileName;
        _entries = entries;
        _acquiredLease = acquiredLease;
    }

    internal static ZipArchiveStreamResult WithAcquiredLease(
        string archiveFileName,
        IReadOnlyList<ZipTrackEntry> entries,
        IDisposable? acquiredLease) =>
        new(archiveFileName, entries, acquiredLease);

    internal string ArchiveFileName => _archiveFileName;
    internal IReadOnlyList<ZipTrackEntry> Entries => _entries;

    /// <summary>
    /// Validates track count and total uncompressed byte limits before starting any response stream.
    /// Returns a 413 Payload Too Large result when a limit is exceeded, or null when within bounds.
    /// </summary>
    internal static IResult? ValidateLimits(IReadOnlyList<ZipTrackEntry> entries, MusicEnricherOptions options)
    {
        var maxTracks = Math.Max(1, options.DownloadZipMaxTracks);
        if (entries.Count > maxTracks)
            return TrackLimitExceeded(maxTracks, entries.Count);

        var maxBytes = Math.Max(1024L * 1024L, options.DownloadZipMaxBytes);
        long totalBytes = 0;
        foreach (var entry in entries)
            totalBytes += entry.ByteSize;

        if (totalBytes > maxBytes)
            return SizeLimitExceeded(maxBytes, totalBytes);

        return null;
    }

    internal static IResult TrackLimitExceeded(int maxTracks, int trackCount) =>
        Results.Json(
            new
            {
                error = "zip_track_limit_exceeded",
                message = $"ZIP download exceeds the maximum of {maxTracks} tracks ({trackCount} requested).",
                maxTracks,
                trackCount,
            },
            statusCode: StatusCodes.Status413PayloadTooLarge);

    internal static IResult SizeLimitExceeded(long maxBytes, long totalBytes)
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

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        var ct = httpContext.RequestAborted;
        var lease = Interlocked.Exchange(ref _acquiredLease, null);
        if (lease is null && _gate is not null)
        {
            lease = await _gate.TryAcquireAsync(_acquireTimeout ?? DefaultAcquireTimeout, ct);
            if (lease is null)
            {
                await ZipBusyResult.Instance.ExecuteAsync(httpContext);
                return;
            }
        }

        try
        {
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = "application/zip";
            httpContext.Response.Headers.CacheControl = "no-store";

            var disposition = new ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName(_archiveFileName);
            httpContext.Response.Headers.ContentDisposition = disposition.ToString();

            await using var archive = await ZipArchive.CreateAsync(
                httpContext.Response.Body,
                ZipArchiveMode.Create,
                leaveOpen: true,
                entryNameEncoding: null,
                cancellationToken: ct);

            foreach (var item in _entries)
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
