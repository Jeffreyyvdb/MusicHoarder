using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace MusicHoarder.Api.Settings.Instance;

internal interface IOptionsProbe
{
    Type OptionsType { get; }

    /// <summary>Binds a fresh options object from <paramref name="candidate"/> and runs every
    /// registered <c>IValidateOptions&lt;T&gt;</c>, data annotations included. Empty means valid.</summary>
    IReadOnlyList<string> Validate(IConfiguration candidate, IServiceProvider services);
}

/// <summary>Mirrors what <c>BindConfiguration</c> plus <c>ValidateDataAnnotations</c> and the custom
/// validators do when a reload rebinds an options class. <c>ReloadNeverThrowsTests</c> pins the
/// mirror against the real <c>IOptionsMonitor</c> pipeline.</summary>
internal sealed class OptionsProbe<TOptions> : IOptionsProbe where TOptions : class, new()
{
    private static OptionsProbe<TOptions>? _instance;

    private readonly string _section;

    private OptionsProbe(string section) => _section = section;

    /// <summary>One probe per options type, so definitions of the same type share it.</summary>
    internal static OptionsProbe<TOptions> For(string section) =>
        _instance ??= new OptionsProbe<TOptions>(section);

    public Type OptionsType => typeof(TOptions);

    public IReadOnlyList<string> Validate(IConfiguration candidate, IServiceProvider services)
    {
        var options = new TOptions();
        try
        {
            candidate.GetSection(_section).Bind(options);
        }
        catch (InvalidOperationException)
        {
            return [$"{_section} could not be read from the configuration."];
        }

        var messages = new List<string>();
        foreach (var validator in services.GetServices<IValidateOptions<TOptions>>())
        {
            var result = validator.Validate(Microsoft.Extensions.Options.Options.DefaultName, options);
            if (result.Failed)
                messages.AddRange(result.Failures ?? [result.FailureMessage ?? $"{_section} is not valid."]);
        }

        return messages;
    }
}

/// <param name="Keys">Every catalog key of the failing options type.</param>
internal sealed record OptionsFailure(Type OptionsType, IReadOnlyList<string> Keys, IReadOnlyList<string> Messages);

/// <summary>Singleton. The one place that knows validation is per options type.</summary>
internal sealed class CandidateValidator(IConfiguration live, IServiceProvider services)
{
    /// <summary>
    /// Validates every options type the catalog touches, as each would bind if
    /// <paramref name="candidate"/> were published. The candidate's overlay names every unpinned key,
    /// so nothing of the live overlay shows through; a pinned key falls to the operator's value in
    /// <c>live</c>, which does not change at runtime.
    /// </summary>
    public IReadOnlyList<OptionsFailure> Check(ResolvedSettings candidate)
    {
        var builder = new ConfigurationBuilder()
            .AddConfiguration(live);

        // If the live overlay is currently suppressing Navidrome for key-loss / origin-mismatch
        // recovery and the candidate clears that recovery state, unmask Navidrome:Enabled before
        // validating so the real Navidrome validator checks the candidate.
        if (!candidate.NavidromeDisabledForRecovery
            && live is IConfigurationRoot root
            && root.Providers.OfType<InstanceSettingsConfigurationProvider>().SingleOrDefault() is { } overlay
            && overlay.Snapshot.NavidromeDisabledForRecovery)
        {
            builder.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Navidrome:Enabled"] = overlay.ReadOperatorValue("Navidrome:Enabled") ?? "true",
            });
        }

        var configuration = builder
            .AddInMemoryCollection(candidate.Overlay)
            .Build();

        using var lifetime = (IDisposable)configuration;
        var failures = new List<OptionsFailure>();
        foreach (var probe in InstanceSettingsCatalog.All.Select(d => d.Probe).Distinct())
        {
            var messages = probe.Validate(configuration, services);
            if (messages.Count == 0)
                continue;

            var keys = InstanceSettingsCatalog.All.Where(d => d.Probe == probe).Select(d => d.Key).ToList();
            failures.Add(new OptionsFailure(probe.OptionsType, keys, messages));
        }

        return failures;
    }
}
