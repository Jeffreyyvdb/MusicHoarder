using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

namespace MusicHoarder.Api.Settings.Instance;

public static class InstanceSettingsConfigurationExtensions
{
    /// <summary>
    /// Call last, immediately before <c>builder.Build()</c>. Adds the overlay provider above every
    /// other source and tracks live operator values from all providers below it so configuration
    /// reloads keep pin detection and live readers on the same snapshot.
    /// </summary>
    public static ConfigurationManager AddInstanceSettings(this ConfigurationManager configuration)
    {
        ((IConfigurationBuilder)configuration).Add(new InstanceSettingsConfigurationSource(configuration));
        return configuration;
    }
}

internal sealed class InstanceSettingsConfigurationSource(IConfigurationRoot root)
    : IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder) =>
        new InstanceSettingsConfigurationProvider(root);
}

/// <summary>
/// Serves <see cref="ResolvedSettings.Overlay"/> and raises the reload token. Reads operator values
/// live from the providers below it and follows their reloads, so pin detection and live options
/// readers always agree on the same snapshot.
/// </summary>
internal sealed class InstanceSettingsConfigurationProvider : ConfigurationProvider, IDisposable
{
    private readonly IReadOnlyList<IConfigurationProvider> _lowerProviders;
    private readonly List<IDisposable> _subscriptions = [];
    private readonly Lock _sync = new();

    private IReadOnlyDictionary<string, string> _saved = new Dictionary<string, string>(StringComparer.Ordinal);
    private IReadOnlyList<SettingsProblem> _problems = [];
    private IReadOnlyDictionary<string, string> _boundOrigins = new Dictionary<string, string>(StringComparer.Ordinal);
    private volatile ResolvedSettings _snapshot;
    private volatile bool _disposed;

    public InstanceSettingsConfigurationProvider(IConfigurationRoot root)
    {
        _lowerProviders = [.. root.Providers.Where(p => !ReferenceEquals(p, this))];
        _snapshot = ResolvedSettings.Resolve(ReadOperatorValues(), _saved, _problems, _boundOrigins);
        Data = ToData(_snapshot);

        foreach (var provider in _lowerProviders)
            _subscriptions.Add(ChangeToken.OnChange(provider.GetReloadToken, OnLowerProviderReloaded));
    }

    /// <summary>What this provider serves now.</summary>
    public ResolvedSettings Snapshot => _snapshot;

    /// <summary>
    /// Reads what the configuration stack below the overlay currently holds for every catalog key,
    /// using the same last-provider-wins precedence as <see cref="ConfigurationRoot"/>.
    /// </summary>
    public Dictionary<string, string?> ReadOperatorValues()
    {
        var values = new Dictionary<string, string?>(InstanceSettingsCatalog.All.Count, StringComparer.Ordinal);
        foreach (var def in InstanceSettingsCatalog.All)
            values[def.Key] = ReadOperatorValue(def.Key);
        return values;
    }

    public string? ReadOperatorValue(string key)
    {
        for (var i = _lowerProviders.Count - 1; i >= 0; i--)
        {
            if (_lowerProviders[i].TryGet(key, out var value))
                return value;
        }
        return null;
    }

    /// <summary>Called by <see cref="IConfigurationRoot.Reload"/> after lower providers have reloaded.</summary>
    public override void Load()
    {
        if (_disposed)
            return;

        lock (_sync)
        {
            var next = ResolvedSettings.Resolve(ReadOperatorValues(), _saved, _problems, _boundOrigins);
            _snapshot = next;
            Data = ToData(next);
        }
    }

    /// <summary>
    /// Swaps the served data and raises a reload. A snapshot that serves the same data as the current
    /// one only replaces the snapshot, so a repeated save disturbs no reader. Callers hold the store's
    /// gate. A reader whose options no longer validate throws out of the reload; the data is already
    /// swapped by then, so the exception is the caller's to contain.
    /// </summary>
    public void Publish(
        ResolvedSettings snapshot,
        IReadOnlyDictionary<string, string> saved,
        IReadOnlyList<SettingsProblem> problems,
        IReadOnlyDictionary<string, string> boundOrigins)
    {
        bool unchanged;
        lock (_sync)
        {
            _saved = new Dictionary<string, string>(saved, StringComparer.Ordinal);
            _problems = [.. problems.Where(p => p.Reason != ResolvedSettings.OriginMismatchReason)];
            _boundOrigins = new Dictionary<string, string>(boundOrigins, StringComparer.Ordinal);

            unchanged = OverlayEquals(snapshot.Overlay, Data);
            _snapshot = snapshot;
            if (!unchanged)
                Data = ToData(snapshot);
        }

        if (!unchanged)
            OnReload();
    }

    private void OnLowerProviderReloaded()
    {
        if (_disposed)
            return;

        bool overlayChanged;
        lock (_sync)
        {
            if (_disposed)
                return;

            var next = ResolvedSettings.Resolve(ReadOperatorValues(), _saved, _problems, _boundOrigins);
            overlayChanged = !OverlayEquals(next.Overlay, Data);
            _snapshot = next;
            if (overlayChanged)
                Data = ToData(next);
        }

        if (overlayChanged)
        {
            try
            {
                OnReload();
            }
            catch
            {
                // Contain reload exceptions from unrelated invalid options readers on background
                // file-watcher threads; the snapshot and overlay are already updated.
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        foreach (var subscription in _subscriptions)
            subscription.Dispose();
        _subscriptions.Clear();
    }

    private static bool OverlayEquals(IReadOnlyDictionary<string, string?> overlay, IDictionary<string, string?> data) =>
        overlay.Count == data.Count
        && overlay.All(kv => data.TryGetValue(kv.Key, out var served) && served == kv.Value);

    private static Dictionary<string, string?> ToData(ResolvedSettings snapshot) =>
        new(snapshot.Overlay, StringComparer.OrdinalIgnoreCase);
}
