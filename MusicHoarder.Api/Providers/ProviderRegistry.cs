using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Providers;

/// <summary>
/// Singleton implementation of <see cref="IProviderRegistry"/> backed by
/// <see cref="MusicHoarderDbContext.ProviderModuleSettings"/>. Reads hit an in-memory snapshot after
/// first load; writes persist to Postgres, swap the snapshot atomically, and wake any background
/// workers idling on that category.
/// </summary>
public sealed class ProviderRegistry : IProviderRegistry
{
    private const int PriorityStep = 100;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IReadOnlyList<IProviderDescriptor> _descriptors;
    private readonly IReadOnlyDictionary<string, IProviderDescriptor> _byId;
    private readonly IReadOnlyDictionary<ProviderCategory, IReadOnlyList<IProviderDescriptor>> _byCategory;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile IReadOnlyDictionary<string, StoredOverride>? _overrides;
    private readonly ConcurrentDictionary<ProviderCategory, TaskCompletionSource<bool>> _signals = new();

    public event Action<ProviderCategory>? Changed;

    private sealed record StoredOverride(bool? Enabled, int? Priority, DateTime? UpdatedAtUtc);

    public ProviderRegistry(
        IServiceScopeFactory scopeFactory,
        IEnumerable<IProviderDescriptor> descriptors)
    {
        _scopeFactory = scopeFactory;
        _descriptors = descriptors.ToList();

        var byId = new Dictionary<string, IProviderDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in _descriptors)
        {
            if (!byId.TryAdd(d.Id, d))
                throw new InvalidOperationException($"Duplicate provider module id '{d.Id}' registered in DI.");
        }

        _byId = byId;
        _byCategory = _descriptors
            .GroupBy(d => d.Category)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<IProviderDescriptor>)g.ToList());
    }

    public async Task<bool> IsEnabledAsync(string moduleId, CancellationToken ct = default)
    {
        if (!_byId.TryGetValue(moduleId, out var descriptor))
            return false;

        var overrides = await LoadOverridesAsync(ct).ConfigureAwait(false);
        return ResolveEnabled(descriptor, overrides);
    }

    public async Task<bool> HasAnyEnabledAsync(ProviderCategory category, CancellationToken ct = default)
    {
        if (!_byCategory.TryGetValue(category, out var list) || list.Count == 0)
            return false;

        var overrides = await LoadOverridesAsync(ct).ConfigureAwait(false);
        foreach (var d in list)
        {
            if (ResolveEnabled(d, overrides))
                return true;
        }
        return false;
    }

    public async Task<int> GetPriorityAsync(string moduleId, CancellationToken ct = default)
    {
        if (!_byId.TryGetValue(moduleId, out var descriptor))
            return int.MaxValue;

        var overrides = await LoadOverridesAsync(ct).ConfigureAwait(false);
        return ResolvePriority(descriptor, overrides);
    }

    public async Task<IReadOnlyList<ProviderModuleState>> GetAllAsync(CancellationToken ct = default)
    {
        var overrides = await LoadOverridesAsync(ct).ConfigureAwait(false);
        var ordered = _descriptors
            .OrderBy(d => d.Category)
            .ThenBy(d => d.SupportsOrdering ? 0 : 1)
            .ThenBy(d => ResolvePriority(d, overrides))
            .ThenBy(d => d.GetDefaultPriority())
            .ThenBy(d => d.Id, StringComparer.Ordinal)
            .ToList();

        var states = new List<ProviderModuleState>(ordered.Count);
        foreach (var d in ordered)
            states.Add(await BuildStateAsync(d, overrides, ct).ConfigureAwait(false));
        return states;
    }

    public async Task<IReadOnlyList<ProviderModuleState>> GetCategoryAsync(
        ProviderCategory category, CancellationToken ct = default)
    {
        if (!_byCategory.TryGetValue(category, out var list) || list.Count == 0)
            return [];

        var overrides = await LoadOverridesAsync(ct).ConfigureAwait(false);
        var ordered = list
            .OrderBy(d => d.SupportsOrdering ? 0 : 1)
            .ThenBy(d => ResolvePriority(d, overrides))
            .ThenBy(d => d.GetDefaultPriority())
            .ThenBy(d => d.Id, StringComparer.Ordinal)
            .ToList();

        var states = new List<ProviderModuleState>(ordered.Count);
        foreach (var d in ordered)
            states.Add(await BuildStateAsync(d, overrides, ct).ConfigureAwait(false));
        return states;
    }

    public async Task<IReadOnlyList<T>> GetEnabledAsync<T>(
        ProviderCategory category,
        IEnumerable<T> candidates,
        Func<T, string> moduleIdOf,
        CancellationToken ct = default)
    {
        var overrides = await LoadOverridesAsync(ct).ConfigureAwait(false);
        var enabled = new List<(T Item, int Priority, int DefaultPriority, string Id)>();

        foreach (var item in candidates)
        {
            var id = moduleIdOf(item);
            if (!_byId.TryGetValue(id, out var descriptor) || descriptor.Category != category)
                continue;
            if (!ResolveEnabled(descriptor, overrides))
                continue;

            enabled.Add((item, ResolvePriority(descriptor, overrides), descriptor.GetDefaultPriority(), descriptor.Id));
        }

        enabled.Sort((a, b) =>
        {
            var cmp = a.Priority.CompareTo(b.Priority);
            if (cmp != 0) return cmp;
            cmp = a.DefaultPriority.CompareTo(b.DefaultPriority);
            if (cmp != 0) return cmp;
            return string.Compare(a.Id, b.Id, StringComparison.Ordinal);
        });

        var result = new List<T>(enabled.Count);
        foreach (var entry in enabled)
            result.Add(entry.Item);
        return result;
    }

    public async Task<ProviderModuleState?> SetEnabledAsync(
        string moduleId, bool? enabled, CancellationToken ct = default)
    {
        if (!_byId.TryGetValue(moduleId, out var descriptor))
            return null;

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

            var existing = await db.ProviderModuleSettings
                .FirstOrDefaultAsync(s => s.ModuleId == descriptor.Id, ct)
                .ConfigureAwait(false);

            var now = DateTime.UtcNow;
            if (existing is null)
            {
                if (enabled is not null)
                {
                    db.ProviderModuleSettings.Add(new ProviderModuleSetting
                    {
                        ModuleId = descriptor.Id,
                        Enabled = enabled,
                        UpdatedAtUtc = now,
                    });
                }
            }
            else
            {
                existing.Enabled = enabled;
                existing.UpdatedAtUtc = now;
                if (existing.Enabled is null && existing.Priority is null && !RetainsSearchHistory(descriptor.Category))
                    db.ProviderModuleSettings.Remove(existing);
            }

            await MirrorLegacyRuntimeSettingAsync(db, descriptor.Id, enabled, now, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            _overrides = null;
        }
        finally
        {
            _lock.Release();
        }

        NotifyCategory(descriptor.Category);
        return await BuildStateAsync(descriptor, await LoadOverridesAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ProviderModuleState>> ReorderCategoryAsync(
        ProviderCategory category,
        IReadOnlyList<string> orderedModuleIds,
        CancellationToken ct = default)
    {
        if (orderedModuleIds is null || orderedModuleIds.Count == 0)
            throw new ArgumentException("Order list must contain at least one provider id.", nameof(orderedModuleIds));

        var info = ProviderCategories.Get(category);
        if (!info.SupportsOrdering)
            throw new ArgumentException($"Category '{info.Id}' does not support priority ordering.", nameof(category));

        if (!_byCategory.TryGetValue(category, out var categoryDescriptors))
            throw new ArgumentException($"Category '{info.Id}' has no registered providers.", nameof(category));

        var orderable = categoryDescriptors.Where(d => d.SupportsOrdering).ToList();
        var orderableById = orderable.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);

        var requested = new List<IProviderDescriptor>(orderedModuleIds.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawId in orderedModuleIds)
        {
            if (string.IsNullOrWhiteSpace(rawId) || !orderableById.TryGetValue(rawId.Trim(), out var descriptor))
                throw new ArgumentException($"Provider '{rawId}' is not an orderable module in category '{info.Id}'.", nameof(orderedModuleIds));
            if (seen.Add(descriptor.Id))
                requested.Add(descriptor);
        }

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = _overrides ?? await LoadOverridesLockedAsync(ct).ConfigureAwait(false);
            // Append any omitted orderable modules in their existing relative order so partial updates
            // still assign a complete, unambiguous priority ranking.
            var remaining = orderable
                .Where(d => !seen.Contains(d.Id))
                .OrderBy(d => ResolvePriority(d, current))
                .ThenBy(d => d.GetDefaultPriority())
                .ThenBy(d => d.Id, StringComparer.Ordinal);
            var fullOrder = requested.Concat(remaining).ToList();

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var ids = fullOrder.Select(d => d.Id).ToList();
            var existingById = await db.ProviderModuleSettings
                .Where(s => ids.Contains(s.ModuleId))
                .ToDictionaryAsync(s => s.ModuleId, StringComparer.OrdinalIgnoreCase, ct)
                .ConfigureAwait(false);

            var now = DateTime.UtcNow;
            for (var i = 0; i < fullOrder.Count; i++)
            {
                var descriptor = fullOrder[i];
                var priority = (i + 1) * PriorityStep;
                if (existingById.TryGetValue(descriptor.Id, out var row))
                {
                    row.Priority = priority;
                    row.UpdatedAtUtc = now;
                }
                else
                {
                    db.ProviderModuleSettings.Add(new ProviderModuleSetting
                    {
                        ModuleId = descriptor.Id,
                        Priority = priority,
                        UpdatedAtUtc = now,
                    });
                }
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            _overrides = null;
        }
        finally
        {
            _lock.Release();
        }

        NotifyCategory(category);
        return await GetCategoryAsync(category, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ProviderModuleState>> ResetCategoryAsync(
        ProviderCategory category, CancellationToken ct = default)
    {
        if (!_byCategory.TryGetValue(category, out var list) || list.Count == 0)
            return [];

        var ids = list.Select(d => d.Id).ToList();

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

            var rows = await db.ProviderModuleSettings
                .Where(s => ids.Contains(s.ModuleId))
                .ToListAsync(ct)
                .ConfigureAwait(false);
            var now = DateTime.UtcNow;
            if (RetainsSearchHistory(category))
            {
                foreach (var row in rows.Where(row => row.Enabled is not null || row.Priority is not null))
                {
                    row.Enabled = null;
                    row.Priority = null;
                    row.UpdatedAtUtc = now;
                }
            }
            else
            {
                db.ProviderModuleSettings.RemoveRange(rows);
            }

            foreach (var id in ids)
                await MirrorLegacyRuntimeSettingAsync(db, id, null, now, ct).ConfigureAwait(false);

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            _overrides = null;
        }
        finally
        {
            _lock.Release();
        }

        NotifyCategory(category);
        return await GetCategoryAsync(category, ct).ConfigureAwait(false);
    }

    internal async Task SaveLegacySettingsAsync(
        MusicHoarderDbContext db,
        Func<Task> stageSettings,
        IReadOnlyList<string> moduleIds,
        CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stageSettings().ConfigureAwait(false);
            if (moduleIds.Count > 0)
            {
                var rows = await db.ProviderModuleSettings
                    .Where(row => moduleIds.Contains(row.ModuleId))
                    .ToListAsync(ct).ConfigureAwait(false);
                // The legacy row provides the new value. Keep any independent priority override.
                foreach (var row in rows)
                {
                    if (row.Priority is null)
                        db.ProviderModuleSettings.Remove(row);
                    else
                    {
                        row.Enabled = null;
                        row.UpdatedAtUtc = DateTime.UtcNow;
                    }
                }
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (moduleIds.Count > 0)
                _overrides = null;
        }
        finally
        {
            _lock.Release();
        }

        foreach (var category in moduleIds.Where(_byId.ContainsKey).Select(id => _byId[id].Category).Distinct())
            NotifyCategory(category);
    }

    public async Task<DateTime?> GetLatestChangeAsync(IEnumerable<string> moduleIds, CancellationToken ct = default)
    {
        var overrides = await LoadOverridesAsync(ct).ConfigureAwait(false);
        return moduleIds.Max(id => overrides.GetValueOrDefault(id)?.UpdatedAtUtc);
    }

    // Keep a timestamp when resetting search sources so older misses also get reconsidered after a restart.
    private static bool RetainsSearchHistory(ProviderCategory category) =>
        category is ProviderCategory.Lyrics or ProviderCategory.AlbumTracklist;

    public Task ObserveChanges(ProviderCategory category) =>
        _signals.GetOrAdd(category, _ => CreateSignal()).Task;

    public async Task<bool> WaitForChangeOrDelayAsync(
        ProviderCategory category, TimeSpan delay, CancellationToken ct = default, Task? observedChange = null)
    {
        var signal = observedChange ?? ObserveChanges(category);
        try
        {
            await signal.WaitAsync(delay, ct).ConfigureAwait(false);
            return !ct.IsCancellationRequested;
        }
        catch (TimeoutException)
        {
            return !ct.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<IReadOnlyDictionary<string, StoredOverride>> LoadOverridesAsync(CancellationToken ct)
    {
        if (_overrides is { } cached)
            return cached;

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await LoadOverridesLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<IReadOnlyDictionary<string, StoredOverride>> LoadOverridesLockedAsync(CancellationToken ct)
    {
        if (_overrides is { } cached)
            return cached;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        return await ReloadFromDbLockedAsync(db, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyDictionary<string, StoredOverride>> ReloadFromDbLockedAsync(
        MusicHoarderDbContext db, CancellationToken ct)
    {
        var rows = await db.ProviderModuleSettings
            .AsNoTracking()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var dict = new Dictionary<string, StoredOverride>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
            dict[row.ModuleId] = new StoredOverride(row.Enabled, row.Priority, row.UpdatedAtUtc);

        // Seamless upgrade bridge: if an existing deployment previously toggled enrichment providers
        // or AI quality grading in RuntimeSettings before ProviderModuleSettings existed, honour
        // those stored booleans for any module without its own explicit Enabled override yet.
        var legacy = await db.RuntimeSettings
            .AsNoTracking()
            .OrderBy(r => r.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (legacy is not null)
        {
            ApplyLegacyFallback(dict, ProviderModuleIds.EnrichmentAcoustId, legacy.EnableAcoustIdProvider, legacy.UpdatedAtUtc);
            ApplyLegacyFallback(dict, ProviderModuleIds.EnrichmentMusicBrainz, legacy.EnableMusicBrainzWebProvider, legacy.UpdatedAtUtc);
            ApplyLegacyFallback(dict, ProviderModuleIds.EnrichmentSpotify, legacy.EnableSpotifyApiProvider, legacy.UpdatedAtUtc);
            ApplyLegacyFallback(dict, ProviderModuleIds.EnrichmentTracker, legacy.EnableTrackerProvider, legacy.UpdatedAtUtc);
            ApplyLegacyFallback(dict, ProviderModuleIds.EnrichmentDeezer, legacy.EnableDeezerProvider, legacy.UpdatedAtUtc);
            ApplyLegacyFallback(dict, ProviderModuleIds.EnrichmentAppleMusic, legacy.EnableAppleMusicProvider, legacy.UpdatedAtUtc);
            ApplyLegacyFallback(dict, ProviderModuleIds.AiGradingChat, legacy.QualityGradingEnabled, legacy.UpdatedAtUtc);
        }

        _overrides = dict;
        return dict;
    }

    private static void ApplyLegacyFallback(
        Dictionary<string, StoredOverride> dict, string moduleId, bool? legacyValue, DateTime? updatedAtUtc)
    {
        if (legacyValue is null)
            return;

        if (dict.TryGetValue(moduleId, out var existing))
        {
            if (existing.Enabled is null)
                dict[moduleId] = existing with { Enabled = legacyValue, UpdatedAtUtc = existing.UpdatedAtUtc ?? updatedAtUtc };
        }
        else
        {
            dict[moduleId] = new StoredOverride(legacyValue, null, updatedAtUtc);
        }
    }

    private static async Task MirrorLegacyRuntimeSettingAsync(
        MusicHoarderDbContext db, string moduleId, bool? enabled, DateTime now, CancellationToken ct)
    {
        if (!IsLegacyBridgedModule(moduleId))
            return;

        var legacy = db.RuntimeSettings.Local.FirstOrDefault()
            ?? await db.RuntimeSettings.OrderBy(r => r.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (legacy is null)
        {
            if (enabled is null)
                return;
            legacy = new RuntimeSettings();
            db.RuntimeSettings.Add(legacy);
        }

        switch (moduleId)
        {
            case ProviderModuleIds.EnrichmentAcoustId: legacy.EnableAcoustIdProvider = enabled; break;
            case ProviderModuleIds.EnrichmentMusicBrainz: legacy.EnableMusicBrainzWebProvider = enabled; break;
            case ProviderModuleIds.EnrichmentSpotify: legacy.EnableSpotifyApiProvider = enabled; break;
            case ProviderModuleIds.EnrichmentTracker: legacy.EnableTrackerProvider = enabled; break;
            case ProviderModuleIds.EnrichmentDeezer: legacy.EnableDeezerProvider = enabled; break;
            case ProviderModuleIds.EnrichmentAppleMusic: legacy.EnableAppleMusicProvider = enabled; break;
            case ProviderModuleIds.AiGradingChat: legacy.QualityGradingEnabled = enabled; break;
        }
        legacy.UpdatedAtUtc = now;
    }

    private static bool IsLegacyBridgedModule(string moduleId) => moduleId is
        ProviderModuleIds.EnrichmentAcoustId
        or ProviderModuleIds.EnrichmentMusicBrainz
        or ProviderModuleIds.EnrichmentSpotify
        or ProviderModuleIds.EnrichmentTracker
        or ProviderModuleIds.EnrichmentDeezer
        or ProviderModuleIds.EnrichmentAppleMusic
        or ProviderModuleIds.AiGradingChat;

    private static bool ResolveEnabled(
        IProviderDescriptor descriptor, IReadOnlyDictionary<string, StoredOverride> overrides) =>
        overrides.TryGetValue(descriptor.Id, out var ov) && ov.Enabled.HasValue
            ? ov.Enabled.Value
            : descriptor.GetDefaultEnabled();

    private static int ResolvePriority(
        IProviderDescriptor descriptor, IReadOnlyDictionary<string, StoredOverride> overrides) =>
        descriptor.SupportsOrdering && overrides.TryGetValue(descriptor.Id, out var ov) && ov.Priority.HasValue
            ? ov.Priority.Value
            : descriptor.GetDefaultPriority();

    private static async Task<ProviderModuleState> BuildStateAsync(
        IProviderDescriptor descriptor,
        IReadOnlyDictionary<string, StoredOverride> overrides,
        CancellationToken ct)
    {
        overrides.TryGetValue(descriptor.Id, out var ov);
        var defaultEnabled = descriptor.GetDefaultEnabled();
        var defaultPriority = descriptor.GetDefaultPriority();
        var enabled = ov?.Enabled ?? defaultEnabled;
        var priority = descriptor.SupportsOrdering && ov?.Priority is { } p ? p : defaultPriority;
        var readiness = await descriptor.CheckReadinessAsync(ct).ConfigureAwait(false);

        return new ProviderModuleState(
            Id: descriptor.Id,
            Category: descriptor.Category,
            DisplayName: descriptor.DisplayName,
            Description: descriptor.Description,
            Enabled: enabled,
            DefaultEnabled: defaultEnabled,
            EnabledOverridden: ov?.Enabled is not null,
            Priority: priority,
            DefaultPriority: defaultPriority,
            PriorityOverridden: descriptor.SupportsOrdering && ov?.Priority is not null,
            SupportsOrdering: descriptor.SupportsOrdering,
            Readiness: readiness,
            UpdatedAtUtc: ov?.UpdatedAtUtc);
    }

    private void NotifyCategory(ProviderCategory category)
    {
        if (_signals.TryRemove(category, out var previous))
            previous.TrySetResult(true);
        Changed?.Invoke(category);
    }

    private static TaskCompletionSource<bool> CreateSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
