using MusicHoarder.Api.Options;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Download;

/// <summary>Which upgrade providers are switched on, in the order to try them.</summary>
internal static class UpgradeProviders
{
    /// <summary>
    /// Download-only providers (yt-dlp) are no <see cref="IUpgradeProvider"/>, so their names are passed
    /// along to keep a chain that lists them from logging "unknown provider".
    /// </summary>
    public static async Task<IReadOnlyList<IUpgradeProvider>> InOrderAsync(
        IEnumerable<IUpgradeProvider> upgradeProviders,
        IEnumerable<IDownloadProvider> downloadProviders,
        MusicEnricherOptions options,
        IProviderRegistry? registry,
        ILogger logger,
        CancellationToken ct) =>
        registry is not null
            ? await registry.GetEnabledAsync(
                ProviderCategory.QualityUpgrade, upgradeProviders, p => ProviderModuleIds.ForUpgradeProvider(p.Name), ct)
            : DownloadProviderChain.Resolve(
                DownloadProviderChain.Names(options),
                upgradeProviders,
                p => p.Name,
                logger,
                ignoreNames: downloadProviders.Select(p => p.Name));
}
