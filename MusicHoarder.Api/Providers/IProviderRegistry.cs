namespace MusicHoarder.Api.Providers;

/// <summary>
/// Central runtime registry for all provider modules. Overlays persisted admin toggles and fallback
/// priorities (<see cref="Persistence.ProviderModuleSetting"/>) on top of configured defaults,
/// notifies background loops immediately when a category changes, and reports readiness for Settings.
/// </summary>
public interface IProviderRegistry
{
    Task<bool> IsEnabledAsync(string moduleId, CancellationToken ct = default);

    /// <summary>True when at least one module registered in <paramref name="category"/> is currently enabled.</summary>
    Task<bool> HasAnyEnabledAsync(ProviderCategory category, CancellationToken ct = default);

    /// <summary>Returns the effective priority (lower runs first) of <paramref name="moduleId"/>, or <c>int.MaxValue</c> if unknown.</summary>
    Task<int> GetPriorityAsync(string moduleId, CancellationToken ct = default);

    /// <summary>All registered provider modules across every category, ordered by category then effective priority.</summary>
    Task<IReadOnlyList<ProviderModuleState>> GetAllAsync(CancellationToken ct = default);

    /// <summary>All registered provider modules in <paramref name="category"/>, ordered by effective priority.</summary>
    Task<IReadOnlyList<ProviderModuleState>> GetCategoryAsync(ProviderCategory category, CancellationToken ct = default);

    /// <summary>
    /// Filters <paramref name="candidates"/> to those currently enabled in <paramref name="category"/>
    /// and orders them by effective runtime priority (lower runs first).
    /// </summary>
    Task<IReadOnlyList<T>> GetEnabledAsync<T>(
        ProviderCategory category,
        IEnumerable<T> candidates,
        Func<T, string> moduleIdOf,
        CancellationToken ct = default);

    /// <summary>
    /// Updates the persisted enabled override for <paramref name="moduleId"/> (<c>null</c> restores
    /// the configured default). Returns <c>null</c> when <paramref name="moduleId"/> is not registered.
    /// </summary>
    Task<ProviderModuleState?> SetEnabledAsync(string moduleId, bool? enabled, CancellationToken ct = default);

    /// <summary>
    /// Sets the fallback priority order for all orderable modules in <paramref name="category"/>.
    /// Modules named in <paramref name="orderedModuleIds"/> receive sequential priorities (100, 200, …);
    /// any remaining orderable modules in the category keep their relative order after them.
    /// Throws <see cref="ArgumentException"/> if an id is unknown, belongs to another category, or is not orderable.
    /// </summary>
    Task<IReadOnlyList<ProviderModuleState>> ReorderCategoryAsync(
        ProviderCategory category,
        IReadOnlyList<string> orderedModuleIds,
        CancellationToken ct = default);

    /// <summary>Clears all persisted enabled and priority overrides for <paramref name="category"/>.</summary>
    Task<IReadOnlyList<ProviderModuleState>> ResetCategoryAsync(ProviderCategory category, CancellationToken ct = default);

    /// <summary>Fires whenever any module's enabled flag or priority changes.</summary>
    event Action<ProviderCategory>? Changed;

    /// <summary>Latest persisted change to an enabled module in the supplied search chain.</summary>
    Task<DateTime?> GetLatestChangeAsync(IEnumerable<string> moduleIds, CancellationToken ct = default) =>
        Task.FromResult<DateTime?>(null);

    /// <summary>Captures the next change before checking readiness or doing work.</summary>
    Task? ObserveChanges(ProviderCategory category) => null;

    /// <summary>
    /// Sleeps for up to <paramref name="delay"/>, waking early if any provider in
    /// <paramref name="category"/> is toggled or reordered. Returns <c>false</c> only when
    /// <paramref name="ct"/> is cancelled.
    /// </summary>
    Task<bool> WaitForChangeOrDelayAsync(ProviderCategory category, TimeSpan delay, CancellationToken ct = default, Task? observedChange = null);
}
