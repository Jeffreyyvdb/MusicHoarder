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

    /// <summary>The effective default for this deployment (a compose-baked default when compose injected
    /// one, otherwise the options class's own initializer).</summary>
    public string DefaultValue { get; }

    /// <summary>When pinned, the setting whose environment variable pins this field (itself when
    /// directly set, or its paired credential when locked to keep a deployment key from moving).</summary>
    public SettingDefinition? PinnedByDefinition { get; }

    /// <summary>True only when the operator's configuration directly supplied a non-blank, non-baked
    /// value for this key. Directly-pinned keys stay out of the overlay so the lower provider shines through.</summary>
    internal bool DirectlyPinned { get; }

    public bool HasValue => !string.IsNullOrWhiteSpace(Value);
    public bool IsPinned => Source == SettingSource.Environment;

    internal ResolvedSetting(
        SettingDefinition definition,
        SettingSource source,
        string value,
        bool hasSavedValue,
        string defaultValue,
        SettingDefinition? pinnedByDefinition,
        bool directlyPinned)
    {
        Definition = definition;
        Source = source;
        Value = value;
        HasSavedValue = hasSavedValue;
        DefaultValue = defaultValue;
        PinnedByDefinition = pinnedByDefinition;
        DirectlyPinned = directlyPinned;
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
    internal const string UndecryptableReason = "A saved secret can no longer be decrypted.";
    internal const string OriginMismatchReason = "The saved credential is bound to a different server URL and was not applied. Save it again for the current URL.";

    private readonly Dictionary<string, ResolvedSetting> _byKey;

    /// <summary>In catalog order, one per definition.</summary>
    public IReadOnlyList<ResolvedSetting> Settings { get; }

    public IReadOnlyList<SettingsProblem> Problems { get; }

    /// <summary>
    /// What the top configuration layer serves: one entry per setting that is not directly pinned,
    /// always holding the saved or effective default value. Always present is what stops a blank
    /// environment value from blanking a default; absent when directly pinned lets the operator's
    /// own value show through untouched. Also disables Navidrome in the key-loss / origin-mismatch
    /// recovery state so the app can boot and let the admin replace the credential.
    /// </summary>
    internal IReadOnlyDictionary<string, string?> Overlay { get; }

    /// <summary>True when Navidrome was disabled in the overlay to let the app boot after a lost key
    /// ring or origin mismatch alongside a pinned Navidrome setting.</summary>
    internal bool NavidromeDisabledForRecovery { get; }

    public ResolvedSetting this[SettingDefinition definition] => _byKey[definition.Key];

    public ResolvedSetting this[string key] => _byKey[key];

    private ResolvedSettings(
        IReadOnlyList<ResolvedSetting> settings,
        IReadOnlyList<SettingsProblem> problems,
        bool disableNavidromeForRecovery)
    {
        Settings = settings;
        Problems = problems;
        NavidromeDisabledForRecovery = disableNavidromeForRecovery;
        _byKey = settings.ToDictionary(s => s.Definition.Key, StringComparer.Ordinal);
        var overlay = settings
            .Where(s => !s.DirectlyPinned)
            .ToDictionary(s => s.Definition.Key, s => (string?)s.Value, StringComparer.OrdinalIgnoreCase);
        if (disableNavidromeForRecovery)
            overlay["Navidrome:Enabled"] = "false";
        Overlay = overlay;
    }

    internal static string? OriginOf(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return null;
        return uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.Unescaped).ToLowerInvariant();
    }

    /// <summary>The layering rule. Pure.</summary>
    /// <param name="operatorValues">What the configuration below the overlay currently holds for each key.</param>
    /// <param name="saved">The usable saved value per key.</param>
    /// <param name="ignored">Saved values to leave out, with the reason.</param>
    /// <param name="boundOrigins">For saved credentials, the origin each credential was saved for.</param>
    public static ResolvedSettings Resolve(
        IReadOnlyDictionary<string, string?> operatorValues,
        IReadOnlyDictionary<string, string> saved,
        IReadOnlyList<SettingsProblem>? ignored = null,
        IReadOnlyDictionary<string, string>? boundOrigins = null)
    {
        var problems = ignored is null ? new List<SettingsProblem>() : [.. ignored];
        var ignoredKeys = problems.SelectMany(p => p.Keys).ToHashSet(StringComparer.Ordinal);

        // Pass 1: inspect operator values and direct pins.
        var opByKey = new Dictionary<string, string?>(InstanceSettingsCatalog.All.Count, StringComparer.Ordinal);
        var directlyPinnedByKey = new Dictionary<string, bool>(InstanceSettingsCatalog.All.Count, StringComparer.Ordinal);
        var effectiveDefaultByKey = new Dictionary<string, string>(InstanceSettingsCatalog.All.Count, StringComparer.Ordinal);

        foreach (var def in InstanceSettingsCatalog.All)
        {
            var op = operatorValues.GetValueOrDefault(def.Key);
            var isComposeBaked = !string.IsNullOrWhiteSpace(op)
                && def.ComposeBakedValues.Contains(op.Trim(), StringComparer.Ordinal);
            var directlyPinned = !string.IsNullOrWhiteSpace(op) && !isComposeBaked;
            // The first baked value is the current one. An older one gives way to it: a compose file from
            // before the change still injects a model its provider may have retired.
            var effectiveDefault = isComposeBaked ? def.ComposeBakedValues[0] : def.Default;

            opByKey[def.Key] = op;
            directlyPinnedByKey[def.Key] = directlyPinned;
            effectiveDefaultByKey[def.Key] = effectiveDefault;
        }

        // Pass 2: a deployment-pinned credential locks its paired origin to the deployment's value,
        // so an app admin (or stale saved URL) cannot redirect the credential to another host.
        var boundPinByOrigin = new Dictionary<string, SettingDefinition>(StringComparer.Ordinal);
        foreach (var binding in InstanceSettingsCatalog.CredentialOriginBindings)
        {
            if (directlyPinnedByKey[binding.Credential.Key] && !directlyPinnedByKey[binding.Origin.Key])
                boundPinByOrigin[binding.Origin.Key] = binding.Credential;
        }

        // Pass 3: resolve each setting.
        var settings = new List<ResolvedSetting>(InstanceSettingsCatalog.All.Count);
        var indexByKey = new Dictionary<string, int>(InstanceSettingsCatalog.All.Count, StringComparer.Ordinal);
        foreach (var def in InstanceSettingsCatalog.All)
        {
            var op = opByKey[def.Key];
            var directlyPinned = directlyPinnedByKey[def.Key];
            var effectiveDefault = effectiveDefaultByKey[def.Key];
            var hasSaved = saved.TryGetValue(def.Key, out var savedValue)
                && !string.IsNullOrWhiteSpace(savedValue)
                && !ignoredKeys.Contains(def.Key);

            ResolvedSetting resolved;
            if (directlyPinned)
            {
                resolved = new ResolvedSetting(def, SettingSource.Environment, op!, hasSaved, effectiveDefault, def, directlyPinned: true);
            }
            else if (boundPinByOrigin.TryGetValue(def.Key, out var pinOwner))
            {
                resolved = new ResolvedSetting(def, SettingSource.Environment, effectiveDefault, hasSaved, effectiveDefault, pinOwner, directlyPinned: false);
            }
            else if (hasSaved)
            {
                resolved = new ResolvedSetting(def, SettingSource.Saved, savedValue!, true, effectiveDefault, null, directlyPinned: false);
            }
            else
            {
                resolved = new ResolvedSetting(def, SettingSource.Default, effectiveDefault, false, effectiveDefault, null, directlyPinned: false);
            }

            indexByKey[def.Key] = settings.Count;
            settings.Add(resolved);
        }

        // Pass 4: enforce saved credential <-> origin pairing so a saved key is never sent to a
        // different origin after an operator changes a pinned URL (or on a mismatched DB state).
        foreach (var binding in InstanceSettingsCatalog.CredentialOriginBindings)
        {
            var credIndex = indexByKey[binding.Credential.Key];
            var cred = settings[credIndex];
            if (cred.Source != SettingSource.Saved)
                continue;

            var orig = settings[indexByKey[binding.Origin.Key]];
            string? recordedOrigin = null;
            if (boundOrigins is not null && boundOrigins.TryGetValue(binding.Credential.Key, out var bo))
                recordedOrigin = OriginOf(bo);
            else if (orig.IsPinned && saved.TryGetValue(binding.Origin.Key, out var savedOrigin))
                recordedOrigin = OriginOf(savedOrigin);
            else if (orig.DirectlyPinned)
                recordedOrigin = OriginOf(orig.DefaultValue);

            var currentOrigin = OriginOf(orig.Value);
            if (recordedOrigin is not null && !string.Equals(recordedOrigin, currentOrigin, StringComparison.Ordinal))
            {
                settings[credIndex] = new ResolvedSetting(
                    binding.Credential, SettingSource.Default, binding.Credential.Default,
                    hasSavedValue: false, binding.Credential.Default, pinnedByDefinition: null, directlyPinned: false);
                if (!problems.Any(p => p.Reason == OriginMismatchReason && p.Keys.Contains(binding.Credential.Key, StringComparer.Ordinal)))
                    problems.Add(new SettingsProblem([binding.Credential.Key], OriginMismatchReason));
            }
        }

        // Pass 5: when a deployment pins part of Navidrome (e.g. BaseUrl) and a saved credential is
        // unreadable or origin-mismatched, dropping the saved fields leaves a URL-only config that
        // fails ValidateOnStart. Disable Navidrome in this recovery state so the app can boot and
        // surface the credential error in Settings.
        var hasPinnedNavidrome = settings.Any(s => s.Definition.Group == SettingGroup.Navidrome && s.IsPinned);
        var hasNavidromeRecoveryProblem = problems.Any(p =>
            (p.Reason == UndecryptableReason || p.Reason == OriginMismatchReason)
            && p.Keys.Any(k => InstanceSettingsCatalog.Find(k)?.Group == SettingGroup.Navidrome));

        // An environment that supplies the whole connection needs no recovery: the problem stays
        // reported for the saved row, and sync keeps running on the operator's values.
        var navidromeComplete = settings
            .Where(s => s.Definition.Group == SettingGroup.Navidrome)
            .All(s => s.HasValue);

        return new ResolvedSettings(
            settings,
            problems,
            disableNavidromeForRecovery: hasPinnedNavidrome && hasNavidromeRecoveryProblem && !navidromeComplete);
    }
}
