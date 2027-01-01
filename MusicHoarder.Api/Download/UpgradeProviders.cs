using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Download;

/// <summary>Which upgrade providers are switched on, in the order to try them.</summary>
internal static class UpgradeProviders
{
    public static Task<IReadOnlyList<IUpgradeProvider>> InOrderAsync(
        IEnumerable<IUpgradeProvider> upgradeProviders, IProviderRegistry registry, CancellationToken ct) =>
        registry.GetEnabledAsync(
            ProviderCategory.QualityUpgrade, upgradeProviders, p => ProviderModuleIds.ForUpgradeProvider(p.Name), ct);
}
