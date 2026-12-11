using Microsoft.Extensions.Configuration;

namespace MusicHoarder.Api.Settings.Instance;

public static class InstanceSettingsServices
{
    /// <summary>
    /// The store and its validator. They need the host's configuration to be the root that
    /// <see cref="InstanceSettingsConfigurationExtensions.AddInstanceSettings"/> extended, which the
    /// store checks when it is first built.
    /// </summary>
    public static IServiceCollection AddInstanceSettingsServices(this IServiceCollection services)
    {
        services.AddSingleton(sp => new CandidateValidator(sp.GetRequiredService<IConfiguration>(), sp));
        services.AddSingleton(sp => new InstanceSettingsStore(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<IConfiguration>() as IConfigurationRoot
                ?? throw new InvalidOperationException("The host's configuration is not a configuration root."),
            sp.GetRequiredService<CandidateValidator>(),
            sp.GetRequiredService<ILogger<InstanceSettingsStore>>()));
        return services;
    }
}
