namespace MusicHoarder.Api.SystemHealth;

public sealed record SystemHealthCheckItem(
    string Id,
    string Name,
    string Category,
    string Status,
    string StatusLabel,
    string? Detail,
    string? Message,
    string? Remediation);

public sealed record SystemWarningItem(
    string Id,
    string Title,
    string Severity,
    string Message,
    string? Remediation);

/// <summary>
/// Sanitized summary of resolved optional-subsystem state, mirroring the startup capability
/// banner in <c>Program.cs</c> without exposing any secrets, keys, or credentials.
/// </summary>
public sealed record SystemCapabilitiesSnapshot(
    string AppVersion,
    bool AutoStartPipeline,
    int AutoScanIntervalMinutes,
    int ScanSettleSeconds,
    bool SpotifyProviderEnabled,
    bool AcoustIdConfigured,
    bool WishlistDownloadsEnabled,
    bool AutoDownloadWishlist,
    bool QualityGradingEnabled,
    bool QualityGradingConfigured,
    bool CanonicalAlbumFetchEnabled,
    bool ExternalCoverArtEnabled,
    bool MagicLinkConsoleFallback,
    bool SlskdConfigured,
    string StorageMode);

public sealed record SystemHealthReport(
    DateTime CheckedAtUtc,
    bool Cached,
    int CacheTtlSeconds,
    string OverallStatus,
    IReadOnlyList<SystemHealthCheckItem> Checks,
    IReadOnlyList<SystemWarningItem> StartupWarnings,
    SystemCapabilitiesSnapshot Capabilities);
