namespace MusicHoarder.Api.Settings.Instance;

/// <summary>One setting as the app sees it now. A class, not a record, so no generated
/// <c>ToString</c> can put a value in a log line.</summary>
public sealed class ResolvedSetting
{
    public SettingDefinition Definition { get; }
    public SettingSource Source { get; }

    /// <summary>A usable saved value exists, even when an environment pin hides it.</summary>
    public bool HasSavedValue { get; }

    /// <summary>The effective value; blank when nothing is set. Only the configuration overlay and the
    /// view mapper (for non-secrets) read it.</summary>
    internal string Value { get; }

    public bool HasValue => !string.IsNullOrWhiteSpace(Value);
    public bool IsPinned => Source == SettingSource.Environment;

    internal ResolvedSetting(SettingDefinition definition, SettingSource source, string value, bool hasSavedValue)
    {
        Definition = definition;
        Source = source;
        Value = value;
        HasSavedValue = hasSavedValue;
    }

    public override string ToString() => $"{Definition.Key} ({Source})";
}

/// <summary>Saved values this build could not use. The values stay in the table, so fixing the cause
/// brings them back.</summary>
/// <param name="Keys">The settings whose saved values are being ignored.</param>
/// <param name="Reason">A validator's message, or that a saved secret can no longer be decrypted.
/// Never contains a value.</param>
public sealed record SettingsProblem(IReadOnlyList<string> Keys, string Reason);

/// <summary>
/// Immutable, published whole and replaced whole. The configuration provider (<see cref="Overlay"/>)
/// and the admin API both read one of these, so what the options classes bind and what the page
/// shows cannot disagree.
/// </summary>
public sealed class ResolvedSettings
{
    private readonly Dictionary<string, ResolvedSetting> _byKey;

    /// <summary>In catalog order, one per definition.</summary>
    public IReadOnlyList<ResolvedSetting> Settings { get; }

    public IReadOnlyList<SettingsProblem> Problems { get; }

    /// <summary>
    /// What the top configuration layer serves: one entry per unpinned setting, always, holding the
    /// saved or default value. Always present is what stops a blank environment value from blanking
    /// a default; absent when pinned lets the operator's own value show through untouched.
    /// </summary>
    internal IReadOnlyDictionary<string, string?> Overlay { get; }

    public ResolvedSetting this[SettingDefinition definition] => _byKey[definition.Key];

    public ResolvedSetting this[string key] => _byKey[key];

    private ResolvedSettings(IReadOnlyList<ResolvedSetting> settings, IReadOnlyList<SettingsProblem> problems)
    {
        Settings = settings;
        Problems = problems;
        _byKey = settings.ToDictionary(s => s.Definition.Key, StringComparer.Ordinal);
        Overlay = settings
            .Where(s => !s.IsPinned)
            .ToDictionary(s => s.Definition.Key, s => (string?)s.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The layering rule. Pure.</summary>
    /// <param name="operatorValues">What the configuration below the overlay holds for each key,
    /// captured once at startup.</param>
    /// <param name="saved">The usable saved value per key.</param>
    /// <param name="ignored">Saved values to leave out, with the reason.</param>
    public static ResolvedSettings Resolve(
        IReadOnlyDictionary<string, string?> operatorValues,
        IReadOnlyDictionary<string, string> saved,
        IReadOnlyList<SettingsProblem>? ignored = null)
    {
        var ignoredKeys = ignored is null
            ? []
            : ignored.SelectMany(p => p.Keys).ToHashSet(StringComparer.Ordinal);

        var settings = new List<ResolvedSetting>(InstanceSettingsCatalog.All.Count);
        foreach (var def in InstanceSettingsCatalog.All)
        {
            var op = operatorValues.GetValueOrDefault(def.Key);
            var hasSaved = saved.TryGetValue(def.Key, out var savedValue)
                && !string.IsNullOrWhiteSpace(savedValue)
                && !ignoredKeys.Contains(def.Key);

            var pinned = !string.IsNullOrWhiteSpace(op)
                && !def.ComposeBakedValues.Contains(op.Trim(), StringComparer.Ordinal);

            settings.Add(pinned
                ? new ResolvedSetting(def, SettingSource.Environment, op!, hasSaved)
                : hasSaved
                    ? new ResolvedSetting(def, SettingSource.Saved, savedValue!, true)
                    : new ResolvedSetting(def, SettingSource.Default, def.Default, false));
        }

        return new ResolvedSettings(settings, ignored ?? []);
    }
}
