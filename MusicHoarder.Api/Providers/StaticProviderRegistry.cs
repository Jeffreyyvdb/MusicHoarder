using System.Collections.Concurrent;

namespace MusicHoarder.Api.Providers;

/// <summary>
/// Lightweight in-memory <see cref="IProviderRegistry"/> for unit tests (and direct construction
/// without a database). Modules can be toggled or reordered in-process with zero EF setup.
/// </summary>
public sealed class StaticProviderRegistry : IProviderRegistry
{
    private readonly Dictionary<string, IProviderDescriptor> _descriptors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool?> _enabledOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int?> _priorityOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<ProviderCategory, TaskCompletionSource<bool>> _signals = new();

    public event Action<ProviderCategory>? Changed;

    public StaticProviderRegistry(IEnumerable<IProviderDescriptor>? descriptors = null)
    {
        if (descriptors is null)
            return;
        foreach (var d in descriptors)
            _descriptors[d.Id] = d;
    }

    public StaticProviderRegistry Register(
        string id,
        ProviderCategory category,
        int defaultPriority = 100,
        bool defaultEnabled = true,
        bool supportsOrdering = true,
        string? displayName = null,
        string? description = null,
        ProviderReadiness? readiness = null)
    {
        _descriptors[id] = new ProviderModuleDescriptor(
            id,
            category,
            displayName ?? id,
            description ?? string.Empty,
            () => defaultPriority,
            () => defaultEnabled,
            supportsOrdering,
            readiness is null ? null : _ => Task.FromResult(readiness));
        return this;
    }

    public Task<bool> IsEnabledAsync(string moduleId, CancellationToken ct = default)
    {
        if (!_descriptors.TryGetValue(moduleId, out var d))
            return Task.FromResult(false);
        return Task.FromResult(_enabledOverrides.TryGetValue(d.Id, out var ov) && ov.HasValue
            ? ov.Value
            : d.GetDefaultEnabled());
    }

    public Task<bool> HasAnyEnabledAsync(ProviderCategory category, CancellationToken ct = default)
    {
        foreach (var d in _descriptors.Values.Where(x => x.Category == category))
        {
            var enabled = _enabledOverrides.TryGetValue(d.Id, out var ov) && ov.HasValue
                ? ov.Value
                : d.GetDefaultEnabled();
            if (enabled)
                return Task.FromResult(true);
        }
        return Task.FromResult(false);
    }

    public Task<int> GetPriorityAsync(string moduleId, CancellationToken ct = default)
    {
        if (!_descriptors.TryGetValue(moduleId, out var d))
            return Task.FromResult(int.MaxValue);
        return Task.FromResult(ResolvePriority(d));
    }

    public async Task<IReadOnlyList<ProviderModuleState>> GetAllAsync(CancellationToken ct = default)
    {
        var list = _descriptors.Values
            .OrderBy(d => d.Category)
            .ThenBy(d => d.SupportsOrdering ? 0 : 1)
            .ThenBy(ResolvePriority)
            .ThenBy(d => d.GetDefaultPriority())
            .ThenBy(d => d.Id, StringComparer.Ordinal)
            .ToList();
        var states = new List<ProviderModuleState>(list.Count);
        foreach (var d in list)
            states.Add(await BuildStateAsync(d, ct));
        return states;
    }

    public async Task<IReadOnlyList<ProviderModuleState>> GetCategoryAsync(ProviderCategory category, CancellationToken ct = default)
    {
        var list = _descriptors.Values
            .Where(d => d.Category == category)
            .OrderBy(d => d.SupportsOrdering ? 0 : 1)
            .ThenBy(ResolvePriority)
            .ThenBy(d => d.GetDefaultPriority())
            .ThenBy(d => d.Id, StringComparer.Ordinal)
            .ToList();
        var states = new List<ProviderModuleState>(list.Count);
        foreach (var d in list)
            states.Add(await BuildStateAsync(d, ct));
        return states;
    }

    public Task<IReadOnlyList<T>> GetEnabledAsync<T>(
        ProviderCategory category,
        IEnumerable<T> candidates,
        Func<T, string> moduleIdOf,
        CancellationToken ct = default)
    {
        var enabled = new List<(T Item, int Priority, int DefaultPriority, string Id)>();
        foreach (var item in candidates)
        {
            var id = moduleIdOf(item);
            if (!_descriptors.TryGetValue(id, out var d) || d.Category != category)
                continue;
            var on = _enabledOverrides.TryGetValue(d.Id, out var ov) && ov.HasValue
                ? ov.Value
                : d.GetDefaultEnabled();
            if (!on) continue;
            enabled.Add((item, ResolvePriority(d), d.GetDefaultPriority(), d.Id));
        }

        enabled.Sort((a, b) =>
        {
            var cmp = a.Priority.CompareTo(b.Priority);
            if (cmp != 0) return cmp;
            cmp = a.DefaultPriority.CompareTo(b.DefaultPriority);
            if (cmp != 0) return cmp;
            return string.Compare(a.Id, b.Id, StringComparison.Ordinal);
        });

        return Task.FromResult<IReadOnlyList<T>>(enabled.Select(e => e.Item).ToList());
    }

    public async Task<ProviderModuleState?> SetEnabledAsync(string moduleId, bool? enabled, CancellationToken ct = default)
    {
        if (!_descriptors.TryGetValue(moduleId, out var d))
            return null;
        _enabledOverrides[d.Id] = enabled;
        Notify(d.Category);
        return await BuildStateAsync(d, ct);
    }

    public Task<IReadOnlyList<ProviderModuleState>> ReorderCategoryAsync(
        ProviderCategory category, IReadOnlyList<string> orderedModuleIds, CancellationToken ct = default)
    {
        var orderable = _descriptors.Values.Where(d => d.Category == category && d.SupportsOrdering).ToList();
        var byId = orderable.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var full = new List<IProviderDescriptor>();
        foreach (var id in orderedModuleIds)
        {
            if (!byId.TryGetValue(id, out var d))
                throw new ArgumentException($"Unknown or non-orderable module '{id}'.", nameof(orderedModuleIds));
            if (seen.Add(d.Id))
                full.Add(d);
        }
        full.AddRange(orderable.Where(d => !seen.Contains(d.Id)).OrderBy(ResolvePriority));
        for (var i = 0; i < full.Count; i++)
            _priorityOverrides[full[i].Id] = (i + 1) * 100;
        Notify(category);
        return GetCategoryAsync(category, ct);
    }

    public Task<IReadOnlyList<ProviderModuleState>> ResetCategoryAsync(ProviderCategory category, CancellationToken ct = default)
    {
        foreach (var d in _descriptors.Values.Where(x => x.Category == category))
        {
            _enabledOverrides.Remove(d.Id);
            _priorityOverrides.Remove(d.Id);
        }
        Notify(category);
        return GetCategoryAsync(category, ct);
    }

    public async Task<bool> WaitForChangeOrDelayAsync(ProviderCategory category, TimeSpan delay, CancellationToken ct = default, Task? observedChange = null)
    {
        var signal = _signals.GetOrAdd(category, _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        try
        {
            var delayTask = Task.Delay(delay, ct);
            var completed = await Task.WhenAny(signal.Task, delayTask).ConfigureAwait(false);
            if (completed == delayTask)
                await delayTask.ConfigureAwait(false);
            return !ct.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private void Notify(ProviderCategory category)
    {
        if (_signals.TryRemove(category, out var previous))
            previous.TrySetResult(true);
        Changed?.Invoke(category);
    }

    private int ResolvePriority(IProviderDescriptor d) =>
        d.SupportsOrdering && _priorityOverrides.TryGetValue(d.Id, out var p) && p.HasValue
            ? p.Value
            : d.GetDefaultPriority();

    private async Task<ProviderModuleState> BuildStateAsync(IProviderDescriptor d, CancellationToken ct)
    {
        _enabledOverrides.TryGetValue(d.Id, out var enOv);
        _priorityOverrides.TryGetValue(d.Id, out var prOv);
        var defaultEnabled = d.GetDefaultEnabled();
        var defaultPriority = d.GetDefaultPriority();
        return new ProviderModuleState(
            d.Id, d.Category, d.DisplayName, d.Description,
            enOv ?? defaultEnabled, defaultEnabled, enOv is not null,
            d.SupportsOrdering && prOv.HasValue ? prOv.Value : defaultPriority,
            defaultPriority, d.SupportsOrdering && prOv.HasValue,
            d.SupportsOrdering, await d.CheckReadinessAsync(ct), null);
    }
}
