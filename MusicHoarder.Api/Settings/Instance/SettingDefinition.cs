using System.Linq.Expressions;

namespace MusicHoarder.Api.Settings.Instance;

/// <summary>How a value is entered and checked. <see cref="Secret"/> also decides the storage column
/// and whether a value may leave the process.</summary>
public enum SettingKind { Text, Url, Email, Secret, Path }

/// <summary>Presentation grouping. Not the validation unit: that is the options type, so a group may
/// span two (Lyrics is LyricsTranscription and LyricsTranslation).</summary>
public enum SettingGroup { Paths, AcoustId, Email, AiGrading, Lyrics, Navidrome, LastFm }

public enum SettingSource
{
    /// <summary>The operator's configuration holds a non-blank value. It wins and the field is locked.</summary>
    Environment,
    Saved,
    /// <summary>Neither: the options class's own initializer.</summary>
    Default,
}

/// <summary>
/// One instance setting. The configuration overlay, pin detection, validation, storage column and
/// API view are all derived from this.
/// </summary>
public sealed class SettingDefinition
{
    /// <summary>The configuration path, e.g. <c>QualityGrading:Model</c>: the row's key and the wire key.</summary>
    public string Key { get; }

    public SettingKind Kind { get; }
    public SettingGroup Group { get; }

    /// <summary>The variable a compose user sets, e.g. <c>QUALITY_GRADING_MODEL</c>.</summary>
    public string ComposeVariable { get; }

    /// <summary>Derived: <c>QualityGrading__Model</c>, what a hand-written deployment sets.</summary>
    public string ConfigVariable => Key.Replace(":", "__", StringComparison.Ordinal);

    /// <summary>Read from <c>new TOptions()</c>, so the options initializer stays the only place a default is written.</summary>
    public string Default { get; }

    /// <summary>
    /// Values the generated compose files of earlier releases inject when the operator set nothing
    /// (<c>${VAR:-default}</c>), the current one first. An operator value equal to one is treated as
    /// unset and resolves to the first. When a compose default changes, put the new value in front and
    /// keep the old ones. A new setting has none, because new compose files pass <c>${VAR:-}</c>.
    /// </summary>
    public IReadOnlyList<string> ComposeBakedValues { get; }

    internal IOptionsProbe Probe { get; }

    internal Type OptionsType => Probe.OptionsType;

    /// <summary>The bound property's name on the options class.</summary>
    internal string PropertyName { get; }

    public bool IsSecret => Kind == SettingKind.Secret;

    private SettingDefinition(string key, string propertyName, SettingKind kind, SettingGroup group,
        string composeVariable, string @default, IReadOnlyList<string> composeBakedValues, IOptionsProbe probe)
    {
        Key = key;
        PropertyName = propertyName;
        Kind = kind;
        Group = group;
        ComposeVariable = composeVariable;
        Default = @default;
        ComposeBakedValues = composeBakedValues;
        Probe = probe;
    }

    /// <param name="section">The options class's <c>SectionName</c>.</param>
    /// <param name="property">The bound property: the key's second half and the source of the default.</param>
    internal static SettingDefinition Define<TOptions>(
        string section,
        Expression<Func<TOptions, string>> property,
        SettingKind kind,
        SettingGroup group,
        string composeVariable,
        params string[] composeBaked) where TOptions : class, new()
    {
        var name = ((MemberExpression)property.Body).Member.Name;
        var key = $"{section}:{name}";
        var @default = property.Compile()(new TOptions()) ?? string.Empty;

        if (kind == SettingKind.Secret && (!string.IsNullOrWhiteSpace(@default) || composeBaked.Length > 0))
            throw new InvalidOperationException($"{key} is a secret, so it cannot have a default or a baked compose value.");

        return new SettingDefinition(key, name, kind, group, composeVariable, @default, composeBaked,
            OptionsProbe<TOptions>.For(section));
    }

    /// <summary>Never prints a value; a definition has none.</summary>
    public override string ToString() => Key;
}
