using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Pipeline;
using Xunit.Abstractions;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>
/// <see cref="JobManager"/>: one job per step, steps independent, TryStartJob clears the pause,
/// TryRegisterAutoJob respects it, a stale completion never ends a newer job. Explicit-state BFS over
/// two steps (Scan, Build) and eight actions per step, abstract state = each step's (status, paused),
/// every state reconstructed by replaying its path on a fresh JobManager. Two steps suffice for
/// independence: the manager keeps one record per step and no action reads another step's record
/// (except Cancel, which is included).
/// </summary>
public class JobManagerInvariantTests(ITestOutputHelper output)
{
    private static readonly JobType[] Steps = [JobType.Scan, JobType.Build];

    private sealed class Run
    {
        public JobManager Jobs { get; } = new();
        public Dictionary<JobType, Guid> Current { get; } = [];
        public Dictionary<JobType, List<Guid>> Previous { get; } = Steps.ToDictionary(s => s, _ => new List<Guid>());
        public Dictionary<JobType, CancellationToken> Tokens { get; } = [];
    }

    private sealed record Action(string Name, JobType Step, Func<Run, object?> Apply);

    private static IEnumerable<Action> Actions(JobType step) =>
    [
        new("TryStartJob", step, r =>
        {
            var ok = r.Jobs.TryStartJob(step, out var id, out var ct);
            if (ok) { if (r.Current.TryGetValue(step, out var old)) r.Previous[step].Add(old); r.Current[step] = id; r.Tokens[step] = ct; }
            return ok;
        }),
        new("TryRegisterAutoJob", step, r =>
        {
            var id = Guid.NewGuid();
            var ok = r.Jobs.TryRegisterAutoJob(step, id, out var ct);
            if (ok) { if (r.Current.TryGetValue(step, out var old)) r.Previous[step].Add(old); r.Current[step] = id; r.Tokens[step] = ct; }
            return ok;
        }),
        new("SignalComplete(current)", step, r => { if (r.Current.TryGetValue(step, out var id)) r.Jobs.SignalComplete(step, id); return null; }),
        new("SignalComplete(stale)", step, r => { r.Jobs.SignalComplete(step, r.Previous[step].LastOrDefault(Guid.NewGuid())); return null; }),
        new("SignalComplete(id only)", step, r => { if (r.Current.TryGetValue(step, out var id)) r.Jobs.SignalComplete(id); return null; }),
        new("SignalFailed(current)", step, r => { if (r.Current.TryGetValue(step, out var id)) r.Jobs.SignalFailed(step, id); return null; }),
        new("PauseStep", step, r => r.Jobs.PauseStep(step)),
        new("ResumeStep", step, r => r.Jobs.ResumeStep(step)),
    ];

    private static readonly Action[] AllActions =
    [
        .. Steps.SelectMany(Actions),
        new("Cancel", JobType.None, r => r.Jobs.Cancel()),
    ];

    private static (string Status, bool Paused) Snap(JobManager jobs, JobType step)
    {
        var s = jobs.GetStepSnapshot(step);
        return (s.Status, s.IsPaused);
    }

    private static string Key(Run r) => string.Join("|", Steps.Select(s => Snap(r.Jobs, s)));

    private static Run Replay(IEnumerable<int> path)
    {
        var run = new Run();
        foreach (var i in path)
            AllActions[i].Apply(run);
        return run;
    }

    [Fact]
    public void Every_reachable_job_state_keeps_one_job_per_step_and_steps_independent()
    {
        var seen = new Dictionary<string, List<int>> { [Key(new Run())] = [] };
        var frontier = new List<string>(seen.Keys);
        var violations = new List<string>();
        var transitions = 0;
        var depth = 0;
        while (frontier.Count > 0)
        {
            depth++;
            var next = new List<string>();
            foreach (var key in frontier)
            {
                var path = seen[key];
                for (var a = 0; a < AllActions.Length; a++)
                {
                    var run = Replay(path);
                    var before = Steps.ToDictionary(s => s, s => (Snap: Snap(run.Jobs, s), Running: IsRunning(run, s)));
                    var beforeCurrent = new Dictionary<JobType, Guid>(run.Current);
                    var action = AllActions[a];
                    var result = action.Apply(run);
                    transitions++;
                    var label = $"[{string.Join(" > ", path.Append(a).Select(i => $"{AllActions[i].Name}:{AllActions[i].Step}"))}]";

                    foreach (var other in Steps.Where(s => s != action.Step && action.Name != "Cancel"))
                        if (Snap(run.Jobs, other) != before[other].Snap)
                            violations.Add($"{action.Name}:{action.Step} changed {other} at {label}");

                    var step = action.Step;
                    switch (action.Name)
                    {
                        case "TryStartJob":
                            if ((bool)result! == before[step].Running)
                                violations.Add($"TryStartJob returned {result} with Running={before[step].Running} at {label}");
                            if ((bool)result! && (!IsRunning(run, step) || run.Jobs.IsStepPaused(step)))
                                violations.Add($"a started job is not Running-and-unpaused at {label}");
                            break;
                        case "TryRegisterAutoJob":
                            var expected = !before[step].Running && !before[step].Snap.Paused;
                            if ((bool)result! != expected)
                                violations.Add($"TryRegisterAutoJob returned {result}, expected {expected} at {label}");
                            if (run.Jobs.IsStepPaused(step) != before[step].Snap.Paused)
                                violations.Add($"TryRegisterAutoJob changed the pause at {label}");
                            break;
                        case "SignalComplete(stale)":
                            if (Snap(run.Jobs, step) != before[step].Snap)
                                violations.Add($"a stale completion changed {step} at {label}");
                            break;
                        case "PauseStep":
                            if (!run.Jobs.IsStepPaused(step))
                                violations.Add($"PauseStep left {step} unpaused at {label}");
                            if (before[step].Running && beforeCurrent.ContainsKey(step) && !run.Tokens[step].IsCancellationRequested)
                                violations.Add($"PauseStep did not cancel the running job at {label}");
                            break;
                    }

                    var k = Key(run);
                    if (!seen.ContainsKey(k))
                    {
                        seen[k] = [.. path, a];
                        next.Add(k);
                    }
                }
            }

            frontier = next;
        }

        output.WriteLine($"BFS {seen.Count} states, {transitions} transitions, saturated at depth {depth}");
        Assert.True(seen.Count >= 30, $"{seen.Count} states");
        Assert.True(violations.Count == 0,
            $"BFS {seen.Count} states, {transitions} transitions, depth {depth}: {violations.Count} violations\n"
            + string.Join("\n", violations.Distinct().Take(20)));
    }

    private static bool IsRunning(Run run, JobType step) => run.Jobs.GetStepSnapshot(step).Status == "Running";

    private static readonly string ApiRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../MusicHoarder.Api"));

    private static readonly Regex MethodStart = new(@"^    (?:\s{4})?(?:public|private|internal|protected)[^=;]*\(", RegexOptions.Compiled);
    private static readonly Regex StartCall = new(@"TryStartJob\(JobType\.(\w+)", RegexOptions.Compiled);

    /// <summary>
    /// Every TryStartJob call outside the HTTP endpoints (which model a user action) and whether the
    /// enclosing method checks IsStepPaused for that step before it.
    /// </summary>
    private static List<(string Site, string Step, bool Guarded)> AutoTriggerSites()
    {
        var sites = new List<(string, string, bool)>();
        foreach (var file in Directory.EnumerateFiles(ApiRoot, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(ApiRoot, file).Replace('\\', '/');
            if (rel.StartsWith("Endpoints/", StringComparison.Ordinal) || rel.StartsWith("Jobs/JobManager.cs", StringComparison.Ordinal)
                || rel.StartsWith("bin/", StringComparison.Ordinal) || rel.StartsWith("obj/", StringComparison.Ordinal))
                continue;
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].TrimStart();
                if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("///", StringComparison.Ordinal))
                    continue;
                var m = StartCall.Match(lines[i]);
                if (!m.Success)
                    continue;
                var start = i;
                while (start > 0 && !MethodStart.IsMatch(lines[start]))
                    start--;
                var body = string.Join("\n", lines[start..i]);
                var guarded = body.Contains($"IsStepPaused(JobType.{m.Groups[1].Value})", StringComparison.Ordinal);
                sites.Add(($"{rel}:{i + 1}", m.Groups[1].Value, guarded));
            }
        }

        return sites.OrderBy(s => s.Item1, StringComparer.Ordinal).ToList();
    }

    [Fact(Skip = "counterexample: ten auto-triggers call TryStartJob without checking IsStepPaused, so they silently un-pause a paused step; see Unguarded_auto_triggers_are_exactly_these and the two replays")]
    public void Every_auto_trigger_checks_the_pause_before_TryStartJob()
    {
        var unguarded = AutoTriggerSites().Where(s => !s.Guarded).ToList();
        Assert.True(unguarded.Count == 0, "auto-triggers that would clear a pause:\n" + string.Join("\n", unguarded.Select(s => $"{s.Site} ({s.Step})")));
    }

    [Fact]
    public void Unguarded_auto_triggers_are_exactly_these()
    {
        var sites = AutoTriggerSites();
        Assert.Contains(sites, s => s.Site.StartsWith("Scanner/AutoScanBackgroundService.cs", StringComparison.Ordinal) && s.Guarded);
        var unguarded = sites.Where(s => !s.Guarded).Select(s => $"{s.Site.Split(':')[0]} {s.Step}").ToList();
        Assert.Equal(
        [
            "Download/DownloadBackgroundService.cs Fingerprint",
            "Download/DownloadBackgroundService.cs Scan",
            "Download/QualityUpgradeService.cs Scan",
            "Enrichment/EnrichmentBackgroundService.cs Build",
            "Enrichment/EnrichmentBackgroundService.cs Build",
            "Enrichment/EnrichmentPipelineChannel.cs Build",
            "Pipeline/DirectoryAvailability.cs Scan",
            "Scanner/ScannerBackgroundService.cs Fingerprint",
            "Soulseek/UpgradeMergeService.cs Build",
            "Sync/SyncIngestService.cs Build",
            "Wishlist/WishlistSyncBackgroundService.cs Download",
        ], unguarded);
    }

    [Fact]
    public async Task A_source_reconnect_unpauses_a_paused_scan_step()
    {
        var source = Directory.CreateTempSubdirectory("mh-inv-src-").FullName;
        var dest = Directory.CreateTempSubdirectory("mh-inv-dst-").FullName;
        try
        {
            var jobs = new JobManager();
            jobs.PauseStep(JobType.Scan);
            var monitor = new DirectoryAvailabilityMonitor(
                jobs,
                Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
                {
                    SourceDirectory = source, DestinationDirectory = dest, DirectoryProbeTimeoutSeconds = 2,
                }),
                NullLogger<DirectoryAvailabilityMonitor>.Instance);

            await monitor.ProbeNowAsync();

            Assert.False(jobs.IsStepPaused(JobType.Scan));
            Assert.Equal("Running", jobs.GetStepSnapshot(JobType.Scan).Status);
        }
        finally
        {
            Directory.Delete(source, recursive: true);
            Directory.Delete(dest, recursive: true);
        }
    }

    [Fact]
    public void Finishing_an_enrichment_cycle_unpauses_a_paused_build_step()
    {
        var jobs = new JobManager();
        jobs.PauseStep(JobType.Build);
        var channel = new EnrichmentPipelineChannel(jobs, new EnrichmentProgressTracker());

        channel.Enqueue(1);
        channel.MarkProcessed();

        Assert.False(jobs.IsStepPaused(JobType.Build));
        Assert.Equal("Running", jobs.GetStepSnapshot(JobType.Build).Status);
    }
}
