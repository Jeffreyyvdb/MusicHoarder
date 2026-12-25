using MusicHoarder.Api.Options;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Download;

/// <summary>
/// Whether a clean edit can be replaced by the configured upgrade providers, and if not, why.
/// Shared by <see cref="ExplicitUpgradeSweep"/> and <see cref="Endpoints.CleanEditEndpoints"/> so
/// status reporting and background queuing never drift apart.
/// </summary>
internal enum ExplicitUpgradeEligibilityStatus
{
    Eligible,
    Kept,
    OwnFile,
    NoProvider,
    NeedsLosslessProvider,
}

internal sealed class ExplicitUpgradeEligibility
{
    private readonly IReadOnlyList<IUpgradeProvider> _providers;
    private readonly MusicEnricherOptions _options;
    private readonly SlskdOptions _slskd;

    public ExplicitUpgradeEligibility(
        IReadOnlyList<IUpgradeProvider> providers,
        MusicEnricherOptions options,
        SlskdOptions slskd)
    {
        _providers = providers;
        _options = options;
        _slskd = slskd;
        HasAnyProvider = providers.Any(p => p.CanUpgrade(UpgradeFloor.ForCleanEdit(".mp3")));
        HasLosslessProvider = providers.Any(p => p.CanUpgrade(UpgradeFloor.ForCleanEdit(".flac")));
    }

    public bool HasAnyProvider { get; }

    public bool HasLosslessProvider { get; }

    public static async Task<ExplicitUpgradeEligibility> ResolveAsync(
        IEnumerable<IUpgradeProvider> upgradeProviders,
        IEnumerable<IDownloadProvider> downloadProviders,
        MusicEnricherOptions options,
        SlskdOptions slskd,
        IProviderRegistry? providerRegistry,
        ILogger logger,
        CancellationToken ct)
    {
        var providers = await UpgradeProviders.InOrderAsync(
            upgradeProviders, downloadProviders, options, providerRegistry, logger, ct);
        return new ExplicitUpgradeEligibility(providers, options, slskd);
    }

    public ExplicitUpgradeEligibilityStatus Evaluate(string sourcePath, string? extension, bool keptClean)
    {
        if (keptClean)
            return ExplicitUpgradeEligibilityStatus.Kept;
        if (!ManagedSourceFiles.Contains(sourcePath, _options, _slskd))
            return ExplicitUpgradeEligibilityStatus.OwnFile;
        if (!HasAnyProvider)
            return ExplicitUpgradeEligibilityStatus.NoProvider;
        if (!_providers.Any(p => p.CanUpgrade(UpgradeFloor.ForCleanEdit(extension))))
            return ExplicitUpgradeEligibilityStatus.NeedsLosslessProvider;
        return ExplicitUpgradeEligibilityStatus.Eligible;
    }

    public static string? FormatExtension(string? extension)
    {
        var trimmed = extension?.Trim().TrimStart('.');
        return string.IsNullOrEmpty(trimmed) ? null : trimmed.ToUpperInvariant();
    }
}
