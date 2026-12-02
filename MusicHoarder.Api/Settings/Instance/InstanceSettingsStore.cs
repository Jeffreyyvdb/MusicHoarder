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
            var (saved, boundOrigins, problems) = ReadUsable(rows);
            var operatorValues = _provider.ReadOperatorValues();

            var candidate = ResolvedSettings.Resolve(operatorValues, saved, problems, boundOrigins);
            foreach (var failure in _validator.Check(candidate))
            {
                var savedKeys = failure.Keys.Where(k => candidate[k].Source == SettingSource.Saved).ToList();
                if (savedKeys.Count == 0)
                    continue;

                // Quarantine only what the saved values caused. If the type still fails without them,
                // the operator's own configuration is invalid, which ValidateOnStart reports as it
                // always has, and the saved values are not the reason to throw them away.
                var quarantine = new SettingsProblem(savedKeys, string.Join(" ", failure.Messages));
                var without = ResolvedSettings.Resolve(operatorValues, saved, [.. problems, quarantine], boundOrigins);
                if (_validator.Check(without).All(f => f.OptionsType != failure.OptionsType))
                    problems.Add(quarantine);
            }

            candidate = ResolvedSettings.Resolve(operatorValues, saved, problems, boundOrigins);
            Publish(candidate, saved, problems, boundOrigins);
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
            var operatorValues = _provider.ReadOperatorValues();
            await using var scope = ScopeAsync(out var db);
            var rows = await db.InstanceSettings.ToListAsync(ct);
            var (savedBefore, boundOrigins, undecryptable) = ReadUsable(rows);

            var currentProblems = Current.Problems
                .Where(p => p.Reason != ResolvedSettings.UndecryptableReason && p.Reason != ResolvedSettings.OriginMismatchReason)
                .Concat(undecryptable)
                .ToList();
            var current = ResolvedSettings.Resolve(operatorValues, savedBefore, currentProblems, boundOrigins);

            var pinned = edit.Edits
                .Where(e => !e.Value.IsClear && current[e.Key].IsPinned)
                .Select(e =>
                {
                    var pin = current[e.Key].PinnedByDefinition ?? e.Key;
                    var message = ReferenceEquals(pin, e.Key)
                        ? $"Set by the environment variable {e.Key.ComposeVariable} ({e.Key.ConfigVariable}). Remove it there to change it here."
                        : $"Locked because {pin.ComposeVariable} ({pin.ConfigVariable}) is set by the environment. Set {e.Key.ComposeVariable} ({e.Key.ConfigVariable}) or remove {pin.ComposeVariable} there to change it.";
                    return new SettingError(e.Key.Key, message);
                })
                .ToList();
            if (pinned.Count > 0)
                return new SaveResult.Rejected(pinned);

            var saved = new Dictionary<string, string>(savedBefore, StringComparer.Ordinal);
            var nextBoundOrigins = new Dictionary<string, string>(boundOrigins, StringComparer.Ordinal);
            foreach (var (def, change) in edit.Edits)
            {
                if (change.IsClear)
                {
                    saved.Remove(def.Key);
                    nextBoundOrigins.Remove(def.Key);
                }
                else
                {
                    saved[def.Key] = change.Value;
                    nextBoundOrigins.Remove(def.Key);
                }
            }

            // An edit lifts the quarantine of the options types it touches, since it may be the fix.
            // An unreadable secret stays reported until that key itself is replaced or cleared.
            var touched = edit.Edits.Keys.Select(d => d.Probe).ToHashSet();
            var edited = edit.Edits.Keys.Select(d => d.Key).ToHashSet(StringComparer.Ordinal);
            var ignored = current.Problems
                .Where(p => p.Reason != ResolvedSettings.UndecryptableReason
                    && p.Reason != ResolvedSettings.OriginMismatchReason
                    && !p.Keys.Any(k => touched.Contains(InstanceSettingsCatalog.Find(k)!.Probe)))
                .Concat(undecryptable.Where(p => !p.Keys.Any(edited.Contains)))
                .ToList();

            var preview = ResolvedSettings.Resolve(operatorValues, saved, ignored, nextBoundOrigins);

            // Changing the origin of a connection that has a saved credential requires supplying a
            // replacement credential (or clearing it) in the same save, so a saved secret is never
            // redirected to another host.
            var originErrors = new List<SettingError>();
            foreach (var binding in InstanceSettingsCatalog.CredentialOriginBindings)
            {
                var credKey = binding.Credential.Key;
                var originKey = binding.Origin.Key;

                if (edit.Edits.ContainsKey(binding.Credential))
                {
                    if (!edit.Edits[binding.Credential].IsClear)
                    {
                        var newOrigin = ResolvedSettings.OriginOf(preview[binding.Origin].Value);
                        if (newOrigin is not null)
                            nextBoundOrigins[credKey] = newOrigin;
                    }
                    continue;
                }

                if (edit.Edits.ContainsKey(binding.Origin)
                    && savedBefore.ContainsKey(credKey)
                    && !current[binding.Credential].IsPinned)
                {
                    var priorOrigin = boundOrigins.TryGetValue(credKey, out var recorded)
                        ? ResolvedSettings.OriginOf(recorded)
                        : ResolvedSettings.OriginOf(current[binding.Origin].Value);
                    var nextOrigin = ResolvedSettings.OriginOf(preview[binding.Origin].Value);
                    if (!string.Equals(priorOrigin, nextOrigin, StringComparison.Ordinal))
                    {
                        originErrors.Add(new SettingError(credKey,
                            $"Changing {originKey} requires entering a new {credKey} or clearing it in the same save."));
                    }
                }
            }
            if (originErrors.Count > 0)
                return new SaveResult.Rejected(originErrors);

            var candidate = ResolvedSettings.Resolve(operatorValues, saved, ignored, nextBoundOrigins);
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
                row.BoundOrigin = nextBoundOrigins.GetValueOrDefault(def.Key);
                row.UpdatedAtUtc = now;
            }

            await db.SaveChangesAsync(ct);
            Publish(candidate, saved, ignored, nextBoundOrigins);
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
    private void Publish(
        ResolvedSettings candidate,
        IReadOnlyDictionary<string, string> saved,
        IReadOnlyList<SettingsProblem> problems,
        IReadOnlyDictionary<string, string> boundOrigins)
    {
        try
        {
            _provider.Publish(candidate, saved, problems, boundOrigins);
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

    private (Dictionary<string, string> Saved, Dictionary<string, string> BoundOrigins, List<SettingsProblem> Problems) ReadUsable(
        IEnumerable<InstanceSetting> rows)
    {
        var saved = new Dictionary<string, string>(StringComparer.Ordinal);
        var boundOrigins = new Dictionary<string, string>(StringComparer.Ordinal);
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
            {
                problems.Add(new SettingsProblem([def.Key], ResolvedSettings.UndecryptableReason));
            }
            else if (!string.IsNullOrWhiteSpace(value))
            {
                saved[def.Key] = value;
                if (!string.IsNullOrWhiteSpace(row.BoundOrigin))
                    boundOrigins[def.Key] = row.BoundOrigin;
            }
        }

        if (unknown.Count > 0)
            _logger.LogWarning("Ignoring saved settings this build does not know: {Keys}", string.Join(", ", unknown));

        return (saved, boundOrigins, problems);
    }
}
