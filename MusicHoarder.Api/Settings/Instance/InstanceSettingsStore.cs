using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Settings.Instance;

/// <summary>
/// Singleton. The only writer of the InstanceSettings table and the only caller of
/// <see cref="InstanceSettingsConfigurationProvider.Publish"/>. One gate serializes writes, and each
/// save validates the rows as the database holds them inside it, so two admins saving at once cannot
/// combine into an invalid state. Nothing here puts a setting's value in a log line.
/// </summary>
public sealed class InstanceSettingsStore
{
    private const string UndecryptableReason = "A saved secret can no longer be decrypted.";

    private readonly IServiceScopeFactory _scopes;
    private readonly IConfigurationRoot _root;
    private readonly InstanceSettingsConfigurationProvider _provider;
    private readonly CandidateValidator _validator;
    private readonly ILogger<InstanceSettingsStore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal InstanceSettingsStore(
        IServiceScopeFactory scopes,
        IConfigurationRoot root,
        CandidateValidator validator,
        ILogger<InstanceSettingsStore> logger)
    {
        _scopes = scopes;
        _root = root;
        _validator = validator;
        _logger = logger;
        _provider = root.Providers.OfType<InstanceSettingsConfigurationProvider>().SingleOrDefault()
            ?? throw new InvalidOperationException(
                "Instance settings are not wired: call builder.Configuration.AddInstanceSettings() before building the host.");
    }

    /// <summary>The published snapshot. Before <see cref="LoadAsync"/> it is what the operator's
    /// configuration and the defaults give.</summary>
    public ResolvedSettings Current => _provider.Snapshot;

    /// <summary>
    /// Startup, after migrations and before the first options read. An empty table (the first boot
    /// after the upgrade) publishes defaults only, which is what ran before. A saved combination that
    /// no longer validates is ignored for its options type and reported, so a reader never throws.
    /// </summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (!ReferenceEquals(_root.Providers.LastOrDefault(), _provider))
            throw new InvalidOperationException(
                "The instance settings provider must be the last configuration source: a source added after it would override saved settings.");

        await _gate.WaitAsync(ct);
        try
        {
            await using var scope = ScopeAsync(out var db);
            var rows = await db.InstanceSettings.AsNoTracking().ToListAsync(ct);
            var (saved, problems) = ReadUsable(rows);

            var candidate = ResolvedSettings.Resolve(_provider.OperatorValues, saved, problems);
            foreach (var failure in _validator.Check(candidate))
            {
                var savedKeys = failure.Keys.Where(k => candidate[k].Source == SettingSource.Saved).ToList();
                if (savedKeys.Count == 0)
                    continue;

                // Quarantine only what the saved values caused. If the type still fails without them,
                // the operator's own configuration is invalid, which ValidateOnStart reports as it
                // always has, and the saved values are not the reason to throw them away.
                var quarantine = new SettingsProblem(savedKeys, string.Join(" ", failure.Messages));
                var without = ResolvedSettings.Resolve(_provider.OperatorValues, saved, [.. problems, quarantine]);
                if (_validator.Check(without).All(f => f.OptionsType != failure.OptionsType))
                    problems.Add(quarantine);
            }

            candidate = ResolvedSettings.Resolve(_provider.OperatorValues, saved, problems);
            Publish(candidate);
            _logger.LogInformation(
                "Instance settings loaded: {Saved} saved, {Pinned} set by the environment, {Problems} problems",
                candidate.Settings.Count(s => s.Source == SettingSource.Saved),
                candidate.Settings.Count(s => s.IsPinned),
                candidate.Problems.Count);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// All or nothing. On <see cref="SaveResult.Rejected"/> the table and every reader are untouched.
    /// On <see cref="SaveResult.Saved"/> every <c>IOptionsMonitor&lt;T&gt;.CurrentValue</c> already
    /// returns the new values. Saving the same edit twice changes nothing the second time.
    /// </summary>
    public async Task<SaveResult> SaveAsync(SettingsEdit edit, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var pinned = edit.Edits
                .Where(e => !e.Value.IsClear && Current[e.Key].IsPinned)
                .Select(e => new SettingError(e.Key.Key,
                    $"Set by the environment variable {e.Key.ComposeVariable} ({e.Key.ConfigVariable}). Remove it there to change it here."))
                .ToList();
            if (pinned.Count > 0)
                return new SaveResult.Rejected(pinned);

            await using var scope = ScopeAsync(out var db);
            var rows = await db.InstanceSettings.ToListAsync(ct);
            var (saved, undecryptable) = ReadUsable(rows);
            foreach (var (def, change) in edit.Edits)
            {
                if (change.IsClear) saved.Remove(def.Key);
                else saved[def.Key] = change.Value;
            }

            // An edit lifts the quarantine of the options types it touches, since it may be the fix.
            // An unreadable secret stays reported until that key itself is replaced or cleared.
            var touched = edit.Edits.Keys.Select(d => d.Probe).ToHashSet();
            var edited = edit.Edits.Keys.Select(d => d.Key).ToHashSet(StringComparer.Ordinal);
            var ignored = Current.Problems
                .Where(p => p.Reason != UndecryptableReason
                    && !p.Keys.Any(k => touched.Contains(InstanceSettingsCatalog.Find(k)!.Probe)))
                .Concat(undecryptable.Where(p => !p.Keys.Any(edited.Contains)))
                .ToList();

            var candidate = ResolvedSettings.Resolve(_provider.OperatorValues, saved, ignored);
            var errors = _validator.Check(candidate)
                .Where(f => touched.Any(p => p.OptionsType == f.OptionsType))
                .SelectMany(f => f.Messages)
                .Select(m => new SettingError(null, m))
                .ToList();
            if (errors.Count > 0)
                return new SaveResult.Rejected(errors);

            var now = DateTime.UtcNow;
            foreach (var (def, change) in edit.Edits)
            {
                var row = rows.SingleOrDefault(r => r.Key == def.Key);
                if (change.IsClear)
                {
                    if (row is not null)
                        db.InstanceSettings.Remove(row);
                    continue;
                }

                if (row is null)
                {
                    row = new InstanceSetting { Key = def.Key };
                    db.InstanceSettings.Add(row);
                }

                row.Value = def.IsSecret ? null : change.Value;
                row.SecretValue = def.IsSecret ? change.Value : null;
                row.UpdatedAtUtc = now;
            }

            await db.SaveChangesAsync(ct);
            Publish(candidate);
            _logger.LogInformation("Instance settings saved: {Keys}", string.Join(", ", edit.Edits.Keys.Select(d => d.Key)));
            return new SaveResult.Saved(candidate);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// A reader whose own configuration is invalid throws from the reload. That reader was already
    /// failing (ValidateOnStart reports it at boot), and a save is validated before it gets here, so
    /// the exception is contained rather than failing the caller after the rows are stored.
    /// </summary>
    private void Publish(ResolvedSettings candidate)
    {
        try
        {
            _provider.Publish(candidate);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("An options reader rejected the reloaded configuration: {ExceptionType}", ex.GetType().Name);
        }
    }

    private AsyncServiceScope ScopeAsync(out MusicHoarderDbContext db)
    {
        var scope = _scopes.CreateAsyncScope();
        db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        return scope;
    }

    private (Dictionary<string, string> Saved, List<SettingsProblem> Problems) ReadUsable(IEnumerable<InstanceSetting> rows)
    {
        var saved = new Dictionary<string, string>(StringComparer.Ordinal);
        var problems = new List<SettingsProblem>();
        var unknown = new List<string>();

        foreach (var row in rows)
        {
            if (InstanceSettingsCatalog.Find(row.Key) is not { } def)
            {
                unknown.Add(row.Key);
                continue;
            }

            var value = def.IsSecret ? row.SecretValue : row.Value;
            if (value is null && def.IsSecret)
                problems.Add(new SettingsProblem([def.Key], UndecryptableReason));
            else if (!string.IsNullOrWhiteSpace(value))
                saved[def.Key] = value;
        }

        if (unknown.Count > 0)
            _logger.LogWarning("Ignoring saved settings this build does not know: {Keys}", string.Join(", ", unknown));

        return (saved, problems);
    }
}
