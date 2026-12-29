using Microsoft.Extensions.DependencyInjection.Extensions;
using MusicHoarder.Api.Composition;

namespace MusicHoarder.Api.Catalog;

public static class CatalogServiceCollectionExtensions
{
    public static IServiceCollection AddCatalog(this IServiceCollection services)
    {
        services.AddSingleton(_ => new CatalogHttpClient(
            SingletonHttpClientFactory.Create(
                timeout: Timeout.InfiniteTimeSpan,
                allowAutoRedirect: false,
                connectTimeout: TimeSpan.FromSeconds(10),
                userAgent: "MusicHoarder-Catalog")));

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IYouTubeMusicSearch, YouTubeMusicSearch>();
        services.AddSingleton<ICatalogVideoStore, CatalogVideoStore>();
        services.AddSingleton<ICatalogAudioLocator, YtDlpAudioLocator>();
        services.AddSingleton<ICatalogAudioResolver, CatalogAudioResolver>();
        services.AddScoped<CatalogLyrics>();
        return services;
    }
}
