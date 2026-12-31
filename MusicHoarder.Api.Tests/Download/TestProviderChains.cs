using MusicHoarder.Api.Download;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>A registry with the given providers switched on, in the order the options list them.</summary>
internal static class TestProviderChains
{
    /// <summary>Music videos are on too. With none of the providers in the options' chain, the first one is used.</summary>
    public static StaticProviderRegistry Downloads(MusicEnricherOptions options, IEnumerable<IDownloadProvider> providers)
    {
        var names = providers.Select(p => p.Name).ToList();
        var chain = InChain(options, names);
        return Register(
                chain.Count > 0 ? chain : names.Take(1), ProviderCategory.Download, ProviderModuleIds.ForDownloadProvider)
            .Register(ProviderModuleIds.MusicVideoYouTube, ProviderCategory.MusicVideo);
    }

    public static StaticProviderRegistry Upgrades(MusicEnricherOptions options, IEnumerable<IUpgradeProvider> providers) =>
        Register(InChain(options, [.. providers.Select(p => p.Name)]), ProviderCategory.QualityUpgrade, ProviderModuleIds.ForUpgradeProvider);

    /// <summary>All of them, in this order.</summary>
    public static StaticProviderRegistry Upgrades(IEnumerable<IUpgradeProvider> providers) =>
        Register(providers.Select(p => p.Name), ProviderCategory.QualityUpgrade, ProviderModuleIds.ForUpgradeProvider);

    private static List<string> InChain(MusicEnricherOptions options, IReadOnlyCollection<string> names) =>
        [.. DownloadProviderChain.Names(options).Where(n => names.Contains(n, StringComparer.OrdinalIgnoreCase))];

    private static StaticProviderRegistry Register(IEnumerable<string> names, ProviderCategory category, Func<string, string> idOf)
    {
        var registry = new StaticProviderRegistry();
        var priority = 0;
        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
            registry.Register(idOf(name), category, defaultPriority: priority += 100);
        return registry;
    }
}
