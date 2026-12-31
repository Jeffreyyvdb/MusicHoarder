namespace MusicHoarder.Api.Providers;

public sealed record ProviderReadiness(
    bool IsReady,
    string? Reason = null,
    string? SettingsTab = null,
    string? SettingsGroup = null)
{
    public static readonly ProviderReadiness Ready = new(true);
    public static ProviderReadiness NotConfigured(
        string reason,
        string? settingsTab = null,
        string? settingsGroup = null) =>
        new(false, reason, settingsTab, settingsGroup);
}

/// <summary>
/// Declarative metadata for a runtime-toggleable provider module. Registered in DI alongside the
/// concrete provider implementation so <see cref="IProviderRegistry"/> discovers every module
/// automatically with no central switch statements. Backed by delegates so registration stays concise
/// while still reading live <see cref="Microsoft.Extensions.Options.IOptionsMonitor{T}"/> defaults.
/// </summary>
public sealed class ProviderModuleDescriptor(
    string id,
    ProviderCategory category,
    string displayName,
    string description,
    Func<int> defaultPriority,
    Func<bool> defaultEnabled,
    bool supportsOrdering = true,
    Func<CancellationToken, Task<ProviderReadiness>>? checkReadiness = null)
{
    public string Id { get; } = id;
    public ProviderCategory Category { get; } = category;
    public string DisplayName { get; } = displayName;
    public string Description { get; } = description;
    /// <summary>True when this module participates in its category's admin-reorderable priority/fallback chain.</summary>
    public bool SupportsOrdering { get; } = supportsOrdering;

    public int GetDefaultPriority() => defaultPriority();
    public bool GetDefaultEnabled() => defaultEnabled();

    public Task<ProviderReadiness> CheckReadinessAsync(CancellationToken ct = default) =>
        checkReadiness is null ? Task.FromResult(ProviderReadiness.Ready) : checkReadiness(ct);
}

/// <summary>Effective runtime view of a single provider module (defaults + persisted admin overrides + readiness).</summary>
public sealed record ProviderModuleState(
    string Id,
    ProviderCategory Category,
    string DisplayName,
    string Description,
    bool Enabled,
    bool DefaultEnabled,
    bool EnabledOverridden,
    int Priority,
    int DefaultPriority,
    bool PriorityOverridden,
    bool SupportsOrdering,
    ProviderReadiness Readiness,
    DateTime? UpdatedAtUtc);
