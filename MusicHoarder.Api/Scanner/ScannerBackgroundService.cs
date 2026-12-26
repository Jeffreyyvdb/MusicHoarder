using Microsoft.Extensions.Options;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Pipeline;

namespace MusicHoarder.Api.Scanner;

public class ScannerBackgroundService(
    IServiceScopeFactory scopeFactory,
    JobManager jobManager,
    IDirectoryAvailability directoryAvailability,
    IOptionsMonitor<MusicEnricherOptions> options,
    IOptions<SyncOptions> syncOptions,
    ILogger<ScannerBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The initial/reconnect scan is owned by DirectoryAvailabilityMonitor, which only
        // triggers once the source directory is actually reachable.
        await foreach (var jobId in jobManager.ScanTriggers.ReadAllAsync(stoppingToken))
        {
            var jobToken = jobManager.GetCancellationToken(JobType.Scan);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, jobToken);
            var ct = linkedCts.Token;

            // Scan roots: the writable wishlist download staging dir when configured & present,
            // then the (read-only) source library when reachable. Each root reconciles deletions
            // only within its own path prefix, so an offline source root never wipes downloaded
            // tracks. The small app-managed roots go FIRST: they hold explicitly-acquired tracks
            // (downloads normally fast-ingest directly, so this is the crash-recovery path), and
            // sweeping them takes seconds — putting the potentially huge, network-mounted source
            // library last means a recovered download isn't stuck behind a minutes-long sweep.
            var roots = ResolveScanRoots(options.CurrentValue, syncOptions.Value, directoryAvailability.Current.SourceAvailable);

            if (roots.Count == 0)
            {
                logger.LogInformation(
                    "Scan {JobId} skipped — no scan roots available (source offline, no download dir)", jobId);
                jobManager.SignalComplete(JobType.Scan, jobId, cancelled: true);
                continue;
            }

            try
            {
                logger.LogInformation("Starting scan job {JobId} over {RootCount} root(s)", jobId, roots.Count);

                using var scope = scopeFactory.CreateScope();
                var indexService = scope.ServiceProvider.GetRequiredService<IIndexService>();

                var newOrChanged = 0;
                foreach (var root in roots)
                {
                    var result = await indexService.IndexAsync(jobId, root, cancellationToken: ct);
                    newOrChanged += result.NewFiles + result.ChangedFiles;

                    logger.LogInformation(
                        "Scan {JobId} root {Root} — Total: {Total}, New: {New}, Changed: {Changed}, Deleted: {Deleted}, Skipped: {Skipped}, Failed: {Failed}, Duration: {Duration:F1}s",
                        jobId, root, result.TotalFiles, result.NewFiles, result.ChangedFiles,
                        result.DeletedFiles, result.SkippedFiles, result.FailedFiles, result.Duration.TotalSeconds);
                }

                jobManager.SignalComplete(JobType.Scan, jobId);

                // Always consume the one-shot flag (even in auto mode) so it never leaks. A
                // download/import-initiated scan cascades to fingerprint regardless of AutoStartPipeline
                // so the explicitly-acquired track flows to the library instead of stalling in manual mode.
                var forceCascade = jobManager.ConsumeForcePipelineCascade(jobId);
                if ((options.CurrentValue.AutoStartPipeline || forceCascade)
                    && newOrChanged > 0
                    && jobManager.TryStartJobUnlessPaused(JobType.Fingerprint, out var fpJobId))
                {
                    logger.LogInformation(
                        "Auto-triggered fingerprint job {FpJobId} after scan {ScanJobId}{Forced}",
                        fpJobId, jobId, forceCascade && !options.CurrentValue.AutoStartPipeline ? " (acquisition-forced)" : "");
                }
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogInformation("Scan {JobId} cancelled via cancel endpoint", jobId);
                jobManager.SignalComplete(JobType.Scan, jobId, cancelled: true);
            }
            catch (OperationCanceledException)
            {
                logger.LogInformation("Scan {JobId} stopped with application", jobId);
                jobManager.SignalComplete(JobType.Scan, jobId, cancelled: true);
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
            {
                // Source went unreachable mid-scan (network drop). Treat as offline, not a hard
                // failure, and re-probe so the availability snapshot / UI banner update promptly.
                logger.LogWarning(
                    "Scan {JobId} aborted — source directory {SourceDirectory} became unreachable: {Message}",
                    jobId, options.CurrentValue.SourceDirectory, ex.Message);
                jobManager.SignalComplete(JobType.Scan, jobId, cancelled: true);
                _ = directoryAvailability.ProbeNowAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Scan {JobId} failed", jobId);
                jobManager.SignalFailed(JobType.Scan, jobId);
            }
        }
    }

    /// <summary>
    /// Orders the scan roots: small app-managed directories (browser uploads, wishlist downloads,
    /// sync-receive staging) first, and the potentially huge read-only <c>SourceDirectory</c> last.
    /// Deduplicates by canonical path so an explicit <see cref="MusicEnricherOptions.UploadDirectory"/>
    /// pointing at <see cref="MusicEnricherOptions.DownloadDirectory"/> is not scanned twice.
    /// </summary>
    internal static List<string> ResolveScanRoots(
        MusicEnricherOptions enricherOptions,
        SyncOptions syncOptions,
        bool sourceAvailable)
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        void TryAdd(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                return;
            var canonical = Path.GetFullPath(dir).TrimEnd('/', '\\');
            if (seen.Add(canonical))
                roots.Add(dir);
        }

        // Browser-uploaded audio files live in UploadDirectory (defaulting to <DownloadDirectory>/uploads).
        // Scanning this small managed root first ensures newly uploaded tracks enter the pipeline
        // immediately without waiting behind a large network-mounted source library. In-flight uploads
        // stream into .incoming/, which IndexService skips as a hidden directory.
        TryAdd(enricherOptions.ResolvedUploadDirectory);

        TryAdd(enricherOptions.DownloadDirectory);

        // Sync-receive managed dir: rows are created directly by the ingest, so scanning it is
        // the crash-recovery safety net (a file orphaned between move and row-insert gets a
        // normal re-enriching ingest). In-flight uploads live in .incoming/, which the indexer
        // skips as a hidden directory.
        if (syncOptions.Mode == SyncMode.Receive)
            TryAdd(syncOptions.SyncedSourceDirectory);

        if (sourceAvailable)
            TryAdd(enricherOptions.SourceDirectory);

        return roots;
    }
}
