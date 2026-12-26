using System.Diagnostics.CodeAnalysis;

namespace MusicHoarder.Api.Settings.Instance;

/// <summary>Set to a non-blank value, or clear. No <c>ToString</c> that prints the value.</summary>
public readonly struct SettingEdit
{
    private readonly string? _value;

    public bool IsClear => _value is null;

    internal string Value => _value ?? throw new InvalidOperationException("A clear has no value.");

    public static SettingEdit Set(string trimmedNonBlank)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trimmedNonBlank);
        return new SettingEdit(trimmedNonBlank);
    }

    public static SettingEdit Clear => default;

    private SettingEdit(string value) => _value = value;

    public override string ToString() => IsClear ? "clear" : "set";
}

/// <param name="Key">Null for an error about a combination of settings.</param>
public sealed record SettingError(string? Key, string Message);

/// <summary>A parsed, per-field-checked set of edits. Only <see cref="TryParse"/> builds one.</summary>
public sealed class SettingsEdit
{
    public const int MaxValueLength = 2000;

    public IReadOnlyDictionary<SettingDefinition, SettingEdit> Edits { get; }

    private SettingsEdit(IReadOnlyDictionary<SettingDefinition, SettingEdit> edits) => Edits = edits;

    /// <summary>
    /// Boundary parse of the wire body. An absent key is untouched; null or blank clears; anything
    /// else is trimmed and set. Rejects an unknown key, a value over <see cref="MaxValueLength"/>
    /// characters or holding a control character, a URL that is not absolute http(s), and an invalid
    /// or placeholder sender address (display names like <c>Name &lt;addr@host&gt;</c> are accepted).
    /// Pin checks need the current snapshot and belong to the store.
    /// </summary>
    public static bool TryParse(
        IReadOnlyDictionary<string, string?> wireValues,
        [NotNullWhen(true)] out SettingsEdit? edit,
        out IReadOnlyList<SettingError> errors)
    {
        var edits = new Dictionary<SettingDefinition, SettingEdit>();
        var found = new List<SettingError>();

        foreach (var (key, wire) in wireValues)
        {
            if (InstanceSettingsCatalog.Find(key) is not { } def)
            {
                found.Add(new SettingError(key, "Unknown setting."));
                continue;
            }

            var trimmed = wire?.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                edits[def] = SettingEdit.Clear;
                continue;
            }

            if (Problem(def, trimmed) is { } message)
                found.Add(new SettingError(key, message));
            else
                edits[def] = SettingEdit.Set(trimmed);
        }

        errors = found;
        edit = found.Count == 0 ? new SettingsEdit(edits) : null;
        return edit is not null;
    }

    private static string? Problem(SettingDefinition def, string value)
    {
        if (value.Length > MaxValueLength)
            return $"Must be at most {MaxValueLength} characters.";
        if (value.Any(char.IsControl))
            return "Must not contain control characters.";

        return def.Kind switch
        {
            SettingKind.Url when !Uri.TryCreate(value, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                => "Must be an absolute http(s) URL.",
            SettingKind.Email when !Auth.ResendOptions.IsValidSender(value)
                => "Enter a sender address on your verified Resend domain.",
            SettingKind.Path when !IsSafeAbsolutePath(value)
                => "Must be an absolute directory path without '..' traversal segments.",
            _ => null,
        };
    }

    internal static bool IsSafeAbsolutePath(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\0', StringComparison.Ordinal))
            return false;
        if (!Path.IsPathFullyQualified(value))
            return false;
        var segments = value.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return !segments.Any(s => s is ".." or ".");
    }
}

/// <summary>The outcome of a save: stored and live, or refused with nothing changed.</summary>
public abstract record SaveResult
{
    private SaveResult() { }

    public sealed record Saved(ResolvedSettings Settings) : SaveResult;

    /// <summary>Nothing was stored and nothing a reader sees has changed.</summary>
    public sealed record Rejected(IReadOnlyList<SettingError> Errors) : SaveResult;
}
