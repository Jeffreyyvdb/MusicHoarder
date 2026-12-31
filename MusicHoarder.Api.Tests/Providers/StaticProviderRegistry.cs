namespace MusicHoarder.Api.Providers;

/// <summary>
/// Lightweight in-memory <see cref="IProviderRegistry"/> for unit tests (and direct construction
/// without a database). Modules can be toggled or reordered in-process with zero EF setup.
/// </summary>
public sealed class StaticProviderRegistry : IProviderRegistry
{
    private readonly Dictionary<string, ProviderModuleDescriptor> _descriptors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool?> _enabledOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int?> _priorityOverrides = new(StringComparer.OrdinalIgnoreCase);

    public StaticProviderRegistry(IEnumerable<ProviderModuleDescriptor>? descriptors = null)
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
        bool supportsOrdering = true)
    {
        _descriptors[id] = new ProviderModuleDescriptor(
            id,
            category,
            id,
            string.Empty,
            () => defaultPriority,
            () => defaultEnabled,
            supportsOrdering,
            checkReadiness: null);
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

    public Task<ProviderModuleState?> SetEnabledAsync(string moduleId, bool? enabled, CancellationToken ct = default)
    {
        if (_descriptors.TryGetValue(moduleId, out var d))
            _enabledOverrides[d.Id] = enabled;
        return Task.FromResult<ProviderModuleState?>(null);
    }

    public Task<IReadOnlyList<ProviderModuleState>> ReorderCategoryAsync(
        ProviderCategory category, IReadOnlyList<string> orderedModuleIds, CancellationToken ct = default)
    {
        var orderable = _descriptors.Values.Where(d => d.Category == category && d.SupportsOrdering).ToList();
        var byId = orderable.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var full = new List<ProviderModuleDescriptor>();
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
        return Task.FromResult<IReadOnlyList<ProviderModuleState>>([]);
    }

    public event Action<ProviderCategory>? Changed { add { } remove { } }

    public Task<IReadOnlyList<ProviderModuleState>> GetAllAsync(CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<ProviderModuleState>> GetCategoryAsync(ProviderCategory category, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<ProviderModuleState>> ResetCategoryAsync(ProviderCategory category, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task<bool> WaitForChangeOrDelayAsync(
        ProviderCategory category, TimeSpan delay, CancellationToken ct = default, Task? observedChange = null) =>
        throw new NotSupportedException();

    private int ResolvePriority(ProviderModuleDescriptor d) =>
        d.SupportsOrdering && _priorityOverrides.TryGetValue(d.Id, out var p) && p.HasValue
            ? p.Value
            : d.GetDefaultPriority();
}
