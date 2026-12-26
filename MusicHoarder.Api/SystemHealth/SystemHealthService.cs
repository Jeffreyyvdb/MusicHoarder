using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Observability;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Pipeline;
using MusicHoarder.Api.Soulseek;
using MusicHoarder.Api.Storage;

namespace MusicHoarder.Api.SystemHealth;

public interface ISystemHealthService
{
    Task<SystemHealthReport> GetReportAsync(bool forceRefresh = false, CancellationToken ct = default);
}

/// <summary>
/// Probes external binaries (fpcalc, ffmpeg, yt-dlp), slskd connectivity, configured directory
/// mounts, free disk space, and startup capability warnings. Results are cached for a short TTL
/// so repeated page loads do not spawn external binaries on every request.
/// </summary>
public sealed partial class SystemHealthService : ISystemHealthService
{
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan BinaryProbeTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan SlskdProbeTimeout = TimeSpan.FromSeconds(3);

    private const long DiskErrorThresholdBytes = 1L * 1024 * 1024 * 1024; // 1 GiB
    private const long DiskWarningThresholdBytes = 5L * 1024 * 1024 * 1024; // 5 GiB

    private readonly IBinaryProbeRunner _binaryRunner;
    private readonly IDirectoryAvailability _directoryAvailability;
    private readonly IStorageVolumeProbe _volumeProbe;
    private readonly ISlskdClient _slskdClient;
    private readonly IMagicLinkSender _magicLinkSender;
    private readonly IOptionsMonitor<MusicEnricherOptions> _enricherOptions;
    private readonly IOptionsMonitor<SlskdOptions> _slskdOptions;
    private readonly IOptionsMonitor<QualityGradingOptions> _qualityOptions;
    private readonly TimeProvider _time;
    private readonly TimeSpan _cacheTtl;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private SystemHealthReport? _cachedReport;
    private DateTimeOffset _cachedAtUtc;

    public SystemHealthService(
        IBinaryProbeRunner binaryRunner,
        IDirectoryAvailability directoryAvailability,
        IStorageVolumeProbe volumeProbe,
        ISlskdClient slskdClient,
        IMagicLinkSender magicLinkSender,
        IOptionsMonitor<MusicEnricherOptions> enricherOptions,
        IOptionsMonitor<SlskdOptions> slskdOptions,
        IOptionsMonitor<QualityGradingOptions> qualityOptions,
        TimeProvider? time = null,
        TimeSpan? cacheTtl = null)
    {
        _binaryRunner = binaryRunner;
        _directoryAvailability = directoryAvailability;
        _volumeProbe = volumeProbe;
        _slskdClient = slskdClient;
        _magicLinkSender = magicLinkSender;
        _enricherOptions = enricherOptions;
        _slskdOptions = slskdOptions;
        _qualityOptions = qualityOptions;
        _time = time ?? TimeProvider.System;
        _cacheTtl = cacheTtl ?? DefaultCacheTtl;
    }

    public async Task<SystemHealthReport> GetReportAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        if (!forceRefresh && _cachedReport is { } current && (now - _cachedAtUtc) < _cacheTtl)
            return current with { Cached = true };

        await _refreshLock.WaitAsync(ct);
        try
        {
            now = _time.GetUtcNow();
            if (!forceRefresh && _cachedReport is { } rechecked && (now - _cachedAtUtc) < _cacheTtl)
                return rechecked with { Cached = true };

            var fresh = await RunProbesAsync(forceRefresh, ct);
            _cachedReport = fresh;
            _cachedAtUtc = _time.GetUtcNow();
            return fresh;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task<SystemHealthReport> RunProbesAsync(bool forceRefresh, CancellationToken ct)
    {
        var enricher = _enricherOptions.CurrentValue;
        var slskd = _slskdOptions.CurrentValue;
        var quality = _qualityOptions.CurrentValue;

        var fpcalcTask = ProbeFpcalcAsync(enricher, ct);
        var ffmpegTask = ProbeFfmpegAsync(enricher, ct);
        var ytDlpTask = ProbeYtDlpAsync(enricher, ct);
        var slskdTask = ProbeSlskdAsync(slskd, ct);
        var dirsTask = GetDirectorySnapshotAsync(forceRefresh, ct);

        await Task.WhenAll(fpcalcTask, ffmpegTask, ytDlpTask, slskdTask, dirsTask);

        var dirSnapshot = await dirsTask;
        var mountsCheck = BuildMountsCheck(enricher, dirSnapshot);
        var downloadDirCheck = BuildDownloadDirectoryCheck(enricher);

        var checks = new List<SystemHealthCheckItem>
        {
            await fpcalcTask,
            await ffmpegTask,
            await ytDlpTask,
            await slskdTask,
            mountsCheck,
            downloadDirCheck,
        };

        var warnings = BuildStartupWarnings(enricher, quality);
        var capabilities = BuildCapabilities(enricher, slskd, quality);
        var overallStatus = ComputeOverallStatus(checks, warnings);

        return new SystemHealthReport(
            CheckedAtUtc: _time.GetUtcNow().UtcDateTime,
            Cached: false,
            CacheTtlSeconds: (int)_cacheTtl.TotalSeconds,
            OverallStatus: overallStatus,
            Checks: checks,
            StartupWarnings: warnings,
            Capabilities: capabilities);
    }

    private async Task<SystemHealthCheckItem> ProbeFpcalcAsync(MusicEnricherOptions opts, CancellationToken ct)
    {
        var binary = string.IsNullOrWhiteSpace(opts.FpcalcPath) ? "fpcalc" : opts.FpcalcPath;
        var result = await _binaryRunner.ProbeAsync(binary, "-version", BinaryProbeTimeout, ct);
        if (result.Found)
        {
            return new SystemHealthCheckItem(
                Id: "fpcalc",
                Name: "fpcalc",
                Category: "binary",
                Status: "pass",
                StatusLabel: "Healthy",
                Detail: ExtractVersion(result.VersionLine, prefixV: true),
                Message: null,
                Remediation: null);
        }

        return new SystemHealthCheckItem(
            Id: "fpcalc",
            Name: "fpcalc",
            Category: "binary",
            Status: "error",
            StatusLabel: result.TimedOut ? "Timed out" : "Error",
            Detail: null,
            Message: result.Error ?? "fpcalc could not be executed.",
            Remediation: "Install Chromaprint (fpcalc) or set MusicEnricher:FpcalcPath so audio fingerprinting can run.");
    }

    private async Task<SystemHealthCheckItem> ProbeFfmpegAsync(MusicEnricherOptions opts, CancellationToken ct)
    {
        var binary = string.IsNullOrWhiteSpace(opts.FfmpegPath) ? "ffmpeg" : opts.FfmpegPath;
        var result = await _binaryRunner.ProbeAsync(binary, "-version", BinaryProbeTimeout, ct);
        if (result.Found)
        {
            return new SystemHealthCheckItem(
                Id: "ffmpeg",
                Name: "ffmpeg",
                Category: "binary",
                Status: "pass",
                StatusLabel: "Healthy",
                Detail: ExtractVersion(result.VersionLine, prefixV: true),
                Message: null,
                Remediation: null);
        }

        return new SystemHealthCheckItem(
            Id: "ffmpeg",
            Name: "ffmpeg",
            Category: "binary",
            Status: "warning",
            StatusLabel: result.TimedOut ? "Timed out" : "Warning",
            Detail: null,
            Message: result.Error ?? "ffmpeg could not be executed.",
            Remediation: "Install ffmpeg or set MusicEnricher:FfmpegPath for audio transcoding and yt-dlp extraction.");
    }

    private async Task<SystemHealthCheckItem> ProbeYtDlpAsync(MusicEnricherOptions opts, CancellationToken ct)
    {
        var binary = string.IsNullOrWhiteSpace(opts.YtDlpPath) ? "yt-dlp" : opts.YtDlpPath;
        var result = await _binaryRunner.ProbeAsync(binary, "--version", BinaryProbeTimeout, ct);
        if (result.Found)
        {
            return new SystemHealthCheckItem(
                Id: "yt-dlp",
                Name: "yt-dlp",
                Category: "binary",
                Status: "pass",
                StatusLabel: "Healthy",
                Detail: ExtractVersion(result.VersionLine, prefixV: false),
                Message: null,
                Remediation: null);
        }

        var severity = opts.EnableWishlistDownloads ? "error" : "warning";
        var label = result.TimedOut ? "Timed out" : (opts.EnableWishlistDownloads ? "Error" : "Not installed");
        return new SystemHealthCheckItem(
            Id: "yt-dlp",
            Name: "yt-dlp",
            Category: "binary",
            Status: severity,
            StatusLabel: label,
            Detail: null,
            Message: opts.EnableWishlistDownloads
                ? (result.Error ?? "yt-dlp is required for wishlist downloads.")
                : "yt-dlp is not installed (optional while wishlist downloads are disabled).",
            Remediation: "Install yt-dlp or set MusicEnricher:YtDlpPath to enable wishlist downloads.");
    }

    private async Task<SystemHealthCheckItem> ProbeSlskdAsync(SlskdOptions opts, CancellationToken ct)
    {
        if (!opts.HasConnection)
        {
            return new SystemHealthCheckItem(
                Id: "slskd",
                Name: "slskd",
                Category: "integration",
                Status: "pass",
                StatusLabel: "Not configured",
                Detail: null,
                Message: "Optional Soulseek download integration is not configured.",
                Remediation: null);
        }

        var safeUrl = LogRedactor.SanitizeUrlForDisplay(opts.BaseUrl);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(SlskdProbeTimeout);

        try
        {
            var state = await _slskdClient.GetApplicationStateAsync(timeoutCts.Token);
            if (state is null)
            {
                return new SystemHealthCheckItem(
                    Id: "slskd",
                    Name: "slskd",
                    Category: "integration",
                    Status: "error",
                    StatusLabel: "Unreachable",
                    Detail: safeUrl,
                    Message: "Could not reach the configured slskd API endpoint.",
                    Remediation: "Verify slskd is running, reachable at Slskd:BaseUrl, and that Slskd:ApiKey is valid.");
            }

            if (!state.IsConnected)
            {
                return new SystemHealthCheckItem(
                    Id: "slskd",
                    Name: "slskd",
                    Category: "integration",
                    Status: "warning",
                    StatusLabel: "Disconnected",
                    Detail: safeUrl,
                    Message: $"slskd responded ({state.ServerState ?? "offline"}) but is not logged into Soulseek.",
                    Remediation: "Open your slskd web UI and verify Soulseek credentials and network connectivity.");
            }

            var downloadsReachable = Directory.Exists(opts.DownloadsDirectory);
            if (!downloadsReachable)
            {
                return new SystemHealthCheckItem(
                    Id: "slskd",
                    Name: "slskd",
                    Category: "integration",
                    Status: "warning",
                    StatusLabel: "Warning",
                    Detail: safeUrl,
                    Message: $"Connected to slskd, but Slskd:DownloadsDirectory ({opts.DownloadsDirectory}) is not reachable.",
                    Remediation: "Bind-mount slskd's completed-downloads folder into the MusicHoarder container at Slskd:DownloadsDirectory.");
            }

            return new SystemHealthCheckItem(
                Id: "slskd",
                Name: "slskd",
                Category: "integration",
                Status: "pass",
                StatusLabel: "Connected",
                Detail: safeUrl,
                Message: string.IsNullOrWhiteSpace(state.Version) ? null : $"slskd {state.Version}",
                Remediation: null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new SystemHealthCheckItem(
                Id: "slskd",
                Name: "slskd",
                Category: "integration",
                Status: "error",
                StatusLabel: "Timed out",
                Detail: safeUrl,
                Message: $"slskd probe timed out after {(int)SlskdProbeTimeout.TotalMilliseconds}ms.",
                Remediation: "Check network routing between MusicHoarder and your slskd container.");
        }
        catch (Exception ex)
        {
            return new SystemHealthCheckItem(
                Id: "slskd",
                Name: "slskd",
                Category: "integration",
                Status: "error",
                StatusLabel: "Error",
                Detail: safeUrl,
                Message: $"slskd probe failed: {ex.Message}",
                Remediation: "Verify slskd is running and accessible at Slskd:BaseUrl.");
        }
    }

    private async Task<DirectoryAvailabilitySnapshot> GetDirectorySnapshotAsync(bool forceRefresh, CancellationToken ct)
    {
        var current = _directoryAvailability.Current;
        if (!forceRefresh && current.CheckedAtUtc != DateTime.MinValue)
            return current;

        return await _directoryAvailability.ProbeNowAsync(ct);
    }

    private SystemHealthCheckItem BuildMountsCheck(MusicEnricherOptions opts, DirectoryAvailabilitySnapshot snapshot)
    {
        var requiresDestination = opts.StorageMode != StorageMode.Hosted;
        var sourceOk = snapshot.SourceAvailable;
        var destOk = !requiresDestination || snapshot.DestinationAvailable;

        var capacities = new List<VolumeCapacity>();
        if (sourceOk && !string.IsNullOrWhiteSpace(snapshot.SourceDirectory))
        {
            if (_volumeProbe.Probe(snapshot.SourceDirectory) is { } cap)
                capacities.Add(cap);
        }
        if (requiresDestination && snapshot.DestinationAvailable && !string.IsNullOrWhiteSpace(snapshot.DestinationDirectory))
        {
            if (_volumeProbe.Probe(snapshot.DestinationDirectory) is { } cap
                && !capacities.Any(existing => existing.IsSameVolumeAs(cap)))
            {
                capacities.Add(cap);
            }
        }

        var minFreeBytes = capacities.Count > 0 ? capacities.Min(c => c.FreeBytes) : (long?)null;
        var freeDetail = minFreeBytes.HasValue ? $"{FormatBytes(minFreeBytes.Value)} free" : null;

        if (!sourceOk || !destOk)
        {
            var missing = new List<string>();
            if (!sourceOk) missing.Add($"source ({snapshot.SourceDirectory})");
            if (!destOk) missing.Add($"destination ({snapshot.DestinationDirectory})");
            return new SystemHealthCheckItem(
                Id: "mounts",
                Name: "Source & destination mounts",
                Category: "storage",
                Status: "error",
                StatusLabel: "Error",
                Detail: freeDetail,
                Message: $"Unreachable mount: {string.Join(" and ", missing)}.",
                Remediation: "Check that the volume is mounted, online, and readable by the MusicHoarder container.");
        }

        if (minFreeBytes is < DiskErrorThresholdBytes)
        {
            return new SystemHealthCheckItem(
                Id: "mounts",
                Name: "Source & destination mounts",
                Category: "storage",
                Status: "error",
                StatusLabel: "Low space",
                Detail: freeDetail,
                Message: $"Critically low free disk space ({freeDetail}) on configured library volume.",
                Remediation: "Free up disk space on the mounted volume to avoid failed library builds or downloads.");
        }

        if (minFreeBytes is < DiskWarningThresholdBytes)
        {
            return new SystemHealthCheckItem(
                Id: "mounts",
                Name: "Source & destination mounts",
                Category: "storage",
                Status: "warning",
                StatusLabel: "Warning",
                Detail: freeDetail,
                Message: $"Low free disk space ({freeDetail}) on configured library volume.",
                Remediation: "Free up disk space on the mounted volume before running large imports or builds.");
        }

        return new SystemHealthCheckItem(
            Id: "mounts",
            Name: "Source & destination mounts",
            Category: "storage",
            Status: "pass",
            StatusLabel: "Healthy",
            Detail: freeDetail,
            Message: null,
            Remediation: null);
    }

    private SystemHealthCheckItem BuildDownloadDirectoryCheck(MusicEnricherOptions opts)
    {
        if (!opts.EnableWishlistDownloads)
        {
            return new SystemHealthCheckItem(
                Id: "download-directory",
                Name: "Download directory",
                Category: "storage",
                Status: "pass",
                StatusLabel: "Disabled",
                Detail: null,
                Message: "Wishlist downloads are disabled.",
                Remediation: null);
        }

        if (string.IsNullOrWhiteSpace(opts.DownloadDirectory))
        {
            return new SystemHealthCheckItem(
                Id: "download-directory",
                Name: "Download directory",
                Category: "storage",
                Status: "warning",
                StatusLabel: "Warning",
                Detail: null,
                Message: "Wishlist downloads enabled but DownloadDirectory is empty",
                Remediation: "Set MusicEnricher:DownloadDirectory to a writable staging folder so the download worker can run.");
        }

        if (!Directory.Exists(opts.DownloadDirectory))
        {
            return new SystemHealthCheckItem(
                Id: "download-directory",
                Name: "Download directory",
                Category: "storage",
                Status: "error",
                StatusLabel: "Error",
                Detail: opts.DownloadDirectory,
                Message: $"Configured DownloadDirectory ({opts.DownloadDirectory}) is not reachable.",
                Remediation: "Create or bind-mount the DownloadDirectory path and ensure MusicHoarder has write permission.");
        }

        var cap = _volumeProbe.Probe(opts.DownloadDirectory);
        var freeDetail = cap is null ? null : $"{FormatBytes(cap.FreeBytes)} free";
        if (cap is { FreeBytes: < DiskErrorThresholdBytes })
        {
            return new SystemHealthCheckItem(
                Id: "download-directory",
                Name: "Download directory",
                Category: "storage",
                Status: "error",
                StatusLabel: "Low space",
                Detail: freeDetail,
                Message: $"Download directory has critically low free space ({freeDetail}).",
                Remediation: "Free up space on the download staging volume.");
        }

        return new SystemHealthCheckItem(
            Id: "download-directory",
            Name: "Download directory",
            Category: "storage",
            Status: "pass",
            StatusLabel: "Healthy",
            Detail: freeDetail,
            Message: null,
            Remediation: null);
    }

    private List<SystemWarningItem> BuildStartupWarnings(
        MusicEnricherOptions enricher,
        QualityGradingOptions quality)
    {
        var warnings = new List<SystemWarningItem>();

        if (enricher.EnableWishlistDownloads && string.IsNullOrWhiteSpace(enricher.DownloadDirectory))
        {
            warnings.Add(new SystemWarningItem(
                Id: "empty-download-directory",
                Title: "Download directory not configured",
                Severity: "warning",
                Message: "MusicEnricher:EnableWishlistDownloads is on but DownloadDirectory is empty — the download worker will idle until it is set.",
                Remediation: "Set MusicEnricher:DownloadDirectory in your environment or compose configuration."));
        }

        if (_magicLinkSender.IsConsoleFallback)
        {
            warnings.Add(new SystemWarningItem(
                Id: "magic-link-console-fallback",
                Title: "Console magic-link fallback active",
                Severity: "info",
                Message: "No email service is configured (Resend API key is blank). Sign-in and invite links are written only to container stdout and are excluded from in-app logs.",
                Remediation: "Configure a Resend API key under Settings → Keys and integrations to deliver sign-in emails."));
        }

        if (enricher.EnableAcoustIdProvider && string.IsNullOrWhiteSpace(enricher.AcoustIdApiKey))
        {
            warnings.Add(new SystemWarningItem(
                Id: "missing-acoustid-key",
                Title: "AcoustID API key not configured",
                Severity: "warning",
                Message: "AcoustID fingerprinting is enabled without an API key, so most tracks will land in Inbox instead of matching automatically.",
                Remediation: "Add a free AcoustID application key under Settings → Keys and integrations."));
        }

        if (quality.Enabled && !quality.IsConfigured)
        {
            warnings.Add(new SystemWarningItem(
                Id: "quality-grading-unconfigured",
                Title: "AI quality grader has no API key",
                Severity: "info",
                Message: "QualityGrading is enabled but no API key is configured, so automatic AI grading is idle.",
                Remediation: "Set QualityGrading:ApiKey under Settings → Keys and integrations or disable QualityGrading."));
        }

        return warnings;
    }

    private SystemCapabilitiesSnapshot BuildCapabilities(
        MusicEnricherOptions enricher,
        SlskdOptions slskd,
        QualityGradingOptions quality)
    {
        var version = typeof(SystemHealthService).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion ?? "1.0.0";
        var plusIdx = version.IndexOf('+');
        if (plusIdx > 0)
            version = version[..plusIdx];

        return new SystemCapabilitiesSnapshot(
            AppVersion: version,
            AutoStartPipeline: enricher.AutoStartPipeline,
            AutoScanIntervalMinutes: enricher.AutoScanIntervalMinutes,
            ScanSettleSeconds: enricher.ScanSettleSeconds,
            SpotifyProviderEnabled: enricher.EnableSpotifyApiProvider,
            AcoustIdConfigured: !string.IsNullOrWhiteSpace(enricher.AcoustIdApiKey),
            WishlistDownloadsEnabled: enricher.EnableWishlistDownloads,
            AutoDownloadWishlist: enricher.AutoDownloadWishlist,
            QualityGradingEnabled: quality.Enabled,
            QualityGradingConfigured: quality.IsConfigured,
            CanonicalAlbumFetchEnabled: enricher.EnableCanonicalAlbumFetch,
            ExternalCoverArtEnabled: enricher.EnableExternalCoverArtFetch,
            MagicLinkConsoleFallback: _magicLinkSender.IsConsoleFallback,
            SlskdConfigured: slskd.HasConnection,
            StorageMode: enricher.StorageMode.ToString());
    }

    private static string ComputeOverallStatus(
        IReadOnlyList<SystemHealthCheckItem> checks,
        IReadOnlyList<SystemWarningItem> warnings)
    {
        if (checks.Any(c => c.Status == "error"))
            return "error";
        if (checks.Any(c => c.Status == "warning") || warnings.Any(w => w.Severity == "warning"))
            return "warning";
        return "pass";
    }

    internal static string? ExtractVersion(string? line, bool prefixV)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;

        var match = VersionTokenRegex().Match(line);
        if (match.Success)
        {
            var token = match.Groups[1].Value;
            return prefixV && !token.StartsWith('v') ? $"v{token}" : token;
        }

        return line.Length > 32 ? line[..32].TrimEnd() : line;
    }

    internal static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit <= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{value:0} {units[unit]}")
            : string.Create(CultureInfo.InvariantCulture, $"{value:0.0} {units[unit]}");
    }

    [GeneratedRegex(@"\b(?:v)?(\d+\.\d+(?:\.\d+)*(?:-[A-Za-z0-9.]+)?)\b")]
    private static partial Regex VersionTokenRegex();
}
