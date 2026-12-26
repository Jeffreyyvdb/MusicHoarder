using Microsoft.Extensions.Options;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Import;

public sealed record BrowserUploadResult(
    string FileName,
    string StoredFileName,
    string StoredPath,
    long SizeBytes,
    bool ScanTriggered,
    Guid? ScanJobId);

public enum BrowserUploadFailureKind
{
    NoUploadDirectory,
    DirectoryNotWritable,
    UnsupportedFormat,
}

public sealed class BrowserUploadException(BrowserUploadFailureKind kind, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public BrowserUploadFailureKind Kind { get; } = kind;
}

public interface IBrowserUploadService
{
    Task<BrowserUploadResult> StageAndTriggerScanAsync(
        string rawFileName,
        Stream content,
        CancellationToken ct);
}

/// <summary>
/// Stages browser-uploaded audio files into the managed uploads root via a hidden <c>.incoming/</c>
/// temp file (skipped by <see cref="IndexService"/>) and atomically moves each completed file into
/// place before triggering a scan with <c>ForcePipelineCascade</c>.
/// </summary>
public sealed class BrowserUploadService(
    IOptionsMonitor<MusicEnricherOptions> options,
    JobManager jobManager,
    ILogger<BrowserUploadService> logger) : IBrowserUploadService
{
    internal const string IncomingSubdir = ".incoming";
    private const int MaxStemLength = 120;

    /// <summary>
    /// Validates and normalizes the file extension against <see cref="IndexService.SupportedExtensions"/>.
    /// Returns null if the file has no extension or an unsupported extension.
    /// </summary>
    public static string? NormalizeExtension(string? rawFileName)
    {
        if (string.IsNullOrWhiteSpace(rawFileName))
            return null;

        var safeName = StripDirectorySegments(rawFileName);
        var ext = Path.GetExtension(safeName).ToLowerInvariant();
        if (string.IsNullOrEmpty(ext))
            return null;

        return IndexService.SupportedExtensions.Contains(ext) ? ext : null;
    }

    /// <summary>
    /// Produces a safe, single-segment filename stem from user-supplied input.
    /// </summary>
    public static string SanitizeStem(string? rawFileName)
    {
        var safeName = StripDirectorySegments(rawFileName ?? string.Empty);
        var rawStem = Path.GetFileNameWithoutExtension(safeName);
        var sanitized = DestinationPathResolver.Sanitize(rawStem).Trim();
        if (sanitized is "" or "." or "..")
            return "track";

        if (sanitized.Length > MaxStemLength)
            sanitized = sanitized[..MaxStemLength].Trim();

        return sanitized is "" or "." or ".." ? "track" : sanitized;
    }

    public async Task<BrowserUploadResult> StageAndTriggerScanAsync(
        string rawFileName,
        Stream content,
        CancellationToken ct)
    {
        var opts = options.CurrentValue;
        var uploadDir = opts.ResolvedUploadDirectory;
        if (string.IsNullOrWhiteSpace(uploadDir))
            throw new BrowserUploadException(
                BrowserUploadFailureKind.NoUploadDirectory,
                "No upload directory is configured.");

        var extension = NormalizeExtension(rawFileName)
            ?? throw new BrowserUploadException(
                BrowserUploadFailureKind.UnsupportedFormat,
                $"Unsupported audio format. Supported formats: {string.Join(", ", IndexService.SupportedExtensions.OrderBy(e => e, StringComparer.Ordinal))}.");

        var displayFileName = StripDirectorySegments(rawFileName);
        if (string.IsNullOrWhiteSpace(displayFileName))
            displayFileName = "track" + extension;

        var canonicalRoot = Path.GetFullPath(uploadDir).TrimEnd('/', '\\');
        var canonicalRootWithSep = canonicalRoot + Path.DirectorySeparatorChar;
        var incomingDir = Contained(Path.Combine(canonicalRoot, IncomingSubdir), canonicalRootWithSep);

        try
        {
            Directory.CreateDirectory(incomingDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Upload directory {UploadDir} is not writable", LogSanitizer.ForLog(canonicalRoot));
            throw new BrowserUploadException(
                BrowserUploadFailureKind.DirectoryNotWritable,
                "The configured upload directory is not writable.",
                ex);
        }

        var tempPath = Contained(
            Path.Combine(incomingDir, Guid.NewGuid().ToString("N") + extension),
            canonicalRootWithSep);
        var created = false;
        long bytesWritten;

        try
        {
            await using (var target = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 128 * 1024,
                useAsync: true))
            {
                created = true;
                await content.CopyToAsync(target, ct);
                await target.FlushAsync(ct);
                bytesWritten = target.Length;
            }

            var stem = SanitizeStem(rawFileName);
            var suffix = Guid.NewGuid().ToString("N")[..8];
            var storedFileName = $"{stem} [{suffix}]{extension}";
            var finalPath = Contained(Path.Combine(canonicalRoot, storedFileName), canonicalRootWithSep);

            File.Move(tempPath, finalPath);
            created = false;

            var (scanTriggered, scanJobId) = TriggerScan();
            logger.LogInformation(
                "Staged browser upload {FileName} ({SizeBytes} bytes) to {Path}; scanTriggered={ScanTriggered}",
                LogSanitizer.ForLog(displayFileName),
                bytesWritten,
                LogSanitizer.ForLog(finalPath),
                scanTriggered);

            return new BrowserUploadResult(
                FileName: displayFileName,
                StoredFileName: storedFileName,
                StoredPath: finalPath,
                SizeBytes: bytesWritten,
                ScanTriggered: scanTriggered,
                ScanJobId: scanJobId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CleanupTempFile(created, tempPath);
            logger.LogWarning(ex, "Failed to write browser upload {FileName}", LogSanitizer.ForLog(displayFileName));
            throw new BrowserUploadException(
                BrowserUploadFailureKind.DirectoryNotWritable,
                "Could not write the uploaded file to the upload directory.",
                ex);
        }
        catch
        {
            CleanupTempFile(created, tempPath);
            throw;
        }
    }

    private (bool Triggered, Guid? JobId) TriggerScan()
    {
        if (jobManager.TryStartJob(JobType.Scan, out var scanJobId, out _))
        {
            jobManager.MarkForcePipelineCascade(scanJobId);
            return (true, scanJobId);
        }

        // A scan is already running — queue one follow-up pass so this upload is picked up as soon
        // as the current run finishes instead of waiting for AutoScanBackgroundService.
        if (jobManager.TryStartJobUnlessPaused(JobType.Scan, out var followUpJobId))
        {
            jobManager.MarkForcePipelineCascade(followUpJobId);
            return (true, followUpJobId);
        }

        return (false, null);
    }

    private static void CleanupTempFile(bool created, string tempPath)
    {
        if (!created)
            return;
        try
        {
            File.Delete(tempPath);
        }
        catch (IOException)
        {
            // Best effort cleanup of temporary upload file.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort cleanup of temporary upload file.
        }
    }

    private static string StripDirectorySegments(string rawFileName)
    {
        var normalized = rawFileName.Replace('\\', '/');
        var lastSlash = normalized.LastIndexOf('/');
        return lastSlash >= 0 ? normalized[(lastSlash + 1)..] : normalized;
    }

    private static string Contained(string path, string canonicalRootWithSeparator)
    {
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(canonicalRootWithSeparator, StringComparison.Ordinal))
            throw new InvalidDataException("path_escapes_root");
        return full;
    }
}
