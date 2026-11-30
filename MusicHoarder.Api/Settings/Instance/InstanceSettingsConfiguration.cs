using Microsoft.Extensions.Configuration;

namespace MusicHoarder.Api.Settings.Instance;

public static class InstanceSettingsConfigurationExtensions
{
    /// <summary>
    /// Call last, immediately before <c>builder.Build()</c>. Captures what the stack so far holds for
    /// each catalog key (the operator's value, for the life of the process) and adds the overlay
    /// provider above every other source.
    /// </summary>
    public static ConfigurationManager AddInstanceSettings(this ConfigurationManager configuration)
    {
        var operatorValues = InstanceSettingsCatalog.All.ToDictionary(d => d.Key, d => configuration[d.Key], StringComparer.Ordinal);
        ((IConfigurationBuilder)configuration).Add(new InstanceSettingsConfigurationSource(operatorValues));
        return configuration;
    }
}

internal sealed class InstanceSettingsConfigurationSource(IReadOnlyDictionary<string, string?> operatorValues)
    : IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder) =>
        new InstanceSettingsConfigurationProvider(operatorValues);
}

/// <summary>
/// Serves <see cref="ResolvedSettings.Overlay"/> and raises the reload token. Until the first save or
/// load it serves what the operator's configuration and the defaults give, so a read before the
/// saved values arrive sees exactly what the app saw before this layer existed.
/// </summary>
internal sealed class InstanceSettingsConfigurationProvider : ConfigurationProvider
{
    private volatile ResolvedSettings _snapshot;

    public InstanceSettingsConfigurationProvider(IReadOnlyDictionary<string, string?> operatorValues)
    {
        OperatorValues = operatorValues;
        _snapshot = ResolvedSettings.Resolve(operatorValues, new Dictionary<string, string>());
        Data = ToData(_snapshot);
    }

    public IReadOnlyDictionary<string, string?> OperatorValues { get; }

    /// <summary>What this provider serves now.</summary>
    public ResolvedSettings Snapshot => _snapshot;

    /// <summary>
    /// Swaps the served data and raises a reload. A snapshot that serves the same data as the current
    /// one only replaces the snapshot, so a repeated save disturbs no reader. Callers hold the store's
    /// gate. A reader whose options no longer validate throws out of the reload; the data is already
    /// swapped by then, so the exception is the caller's to contain.
    /// </summary>
    public void Publish(ResolvedSettings snapshot)
    {
        var unchanged = snapshot.Overlay.Count == Data.Count
            && snapshot.Overlay.All(kv => Data.TryGetValue(kv.Key, out var served) && served == kv.Value);
        _snapshot = snapshot;
        if (unchanged)
            return;

        Data = ToData(snapshot);
        OnReload();
    }

    private static Dictionary<string, string?> ToData(ResolvedSettings snapshot) =>
        new(snapshot.Overlay, StringComparer.OrdinalIgnoreCase);
}
