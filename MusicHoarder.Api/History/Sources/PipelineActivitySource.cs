using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Snapshots;

namespace MusicHoarder.Api.History.Sources;

/// <summary>
/// The machine itself: each ingest run — a scan of the source share and the fingerprint / enrich /
/// build work it cascaded into — plus the two things that explain a change the owner did not make,
/// namely the app updating and the pipeline's own settings moving.
/// </summary>
public sealed class PipelineActivitySource(MusicHoarderDbContext db) : IActivitySource
{
    private static readonly IReadOnlySet<string> DeclaredCategories =
        new HashSet<string>(StringComparer.Ordinal) { ActivityCategory.Pipeline };

    public IReadOnlySet<string> Categories => DeclaredCategories;

    public Task<IReadOnlyList<HistorySummary>> CollectAsync(ActivityWindow window, CancellationToken ct)
        => CollectAsync(db, window, ct);

    public async Task<IReadOnlyList<HistorySummary>> CollectAsync(
        MusicHoarderDbContext context, ActivityWindow window, CancellationToken ct)
    {
        var summaries = await CollectRunsAsync(context, window, ct);
        summaries.AddRange(await CollectPipelineChangesAsync(context, window, ct));
        return summaries;
    }

    /// <summary>
    /// Whether a run belongs in History. A run still going, failed or cancelled always does. A finished
    /// or interrupted one only when it changed something a person can act on: new tracks, or tracks that need review
    /// or failed. <c>NewlyBuilt</c> deliberately does not count, since Copied also rises when an
    /// earlier re-tag or rebuild finishes and a new song already shows as a new track. Runs recorded
    /// before the delta columns existed (null) only kept library-wide totals, so they are left out.
    /// </summary>
    private static readonly Expression<Func<IngestRun, bool>> ReportsAChange = r =>
        r.Status == IngestRunStatus.Running
        || r.Status == IngestRunStatus.Failed
        || r.Status == IngestRunStatus.Cancelled
        || r.NewTracks > 0 || r.NewReview > 0 || r.NewFailed > 0;

    private static async Task<List<HistorySummary>> CollectRunsAsync(
        MusicHoarderDbContext context, ActivityWindow window, CancellationToken ct)
    {
        var runs = await context.IngestRuns
            .AsNoTracking()
            .Where(r => r.StartedAtUtc >= window.FromUtc && r.StartedAtUtc <= window.ToUtc)
            .Where(ReportsAChange)
            .OrderByDescending(r => r.StartedAtUtc)
            .Take(window.MaxRowsPerSource)
            .Select(r => new
            {
                r.Id, r.StartedAtUtc, r.EndedAtUtc, r.Status, r.TriggerLabel,
                r.NewTracks, r.NewlyBuilt, r.NewReview, r.NewFailed,
            })
            .ToListAsync(ct);

        return runs.Select(r =>
        {
            var newTracks = r.NewTracks ?? 0;
            var (kind, tint, headline) = r.Status switch
            {
                IngestRunStatus.Running => (
                    "scan-running", ActivityTint.Info,
                    newTracks > 0
                        ? $"Scanning the source library, {ActivityText.Plural(newTracks, "new track")} so far"
                        : "Scanning the source library"),
                IngestRunStatus.Failed => (
                    "scan-failed", ActivityTint.Error,
                    "The scan failed"),
                IngestRunStatus.Cancelled => (
                    "scan-cancelled", ActivityTint.Info,
                    "Scan cancelled"),
                IngestRunStatus.Interrupted => (
                    "scan-interrupted", ActivityTint.Warn,
                    newTracks > 0
                        ? $"The scan was interrupted after finding {ActivityText.Plural(newTracks, "new track")}"
                        : "The pipeline run was interrupted"),
                _ => (
                    "scan-completed", ActivityTint.Ok,
                    newTracks > 0
                        ? $"Scan found {ActivityText.Plural(newTracks, "new track")}"
                        : "Pipeline run finished"),
            };

            var parts = new List<string>();
            if (r.NewlyBuilt > 0) parts.Add($"{r.NewlyBuilt} built");
            if (r.NewReview > 0) parts.Add($"{r.NewReview} to review");
            if (r.NewFailed > 0) parts.Add($"{r.NewFailed} failed");
            if (!string.IsNullOrWhiteSpace(r.TriggerLabel)) parts.Add($"triggered by {r.TriggerLabel}");

            return ActivityText.Summary(
                ActivityCategory.Pipeline, kind, tint,
                idKey: r.Id.ToString(),
                headline: headline,
                detail: parts.Count > 0 ? string.Join(" · ", parts) : null,
                items: [new ActivityItem(null, null, null, null, r.EndedAtUtc ?? r.StartedAtUtc)],
                runId: r.Id);
        }).ToList();
    }

    /// <summary>
    /// The app updating, and the pipeline's behaviour changing under it.
    /// <para>
    /// Both are read off <see cref="EnrichmentSnapshot"/>, which already stamps the running version and
    /// a hash of the behavioural config every time a run finalizes — a new hash means a new snapshot
    /// row rather than a refresh of the existing one, so a change of either between consecutive
    /// snapshots <i>is</i> the transition. This is the answer to "why did my match rate move
    /// overnight", and it needs no new column to say it.
    /// </para>
    /// <para>
    /// The caveat worth knowing: a snapshot for an existing (version, config) is refreshed in place, so
    /// the timestamp is when that combination was last seen, not the instant it began.
    /// </para>
    /// </summary>
    private static async Task<List<HistorySummary>> CollectPipelineChangesAsync(
        MusicHoarderDbContext context, ActivityWindow window, CancellationToken ct)
    {
        // One extra snapshot from before the window, so a change on the very first in-window row is
        // still recognised as a change rather than looking like the beginning of time.
        var snapshots = await context.EnrichmentSnapshots
            .AsNoTracking()
            .Where(s => s.CapturedAtUtc <= window.ToUtc)
            .OrderByDescending(s => s.CapturedAtUtc)
            .ThenByDescending(s => s.Id)
            .Take(200)
            .Select(s => new { s.Id, s.CapturedAtUtc, s.Version, s.ConfigHash, s.ConfigJson })
            .ToListAsync(ct);

        var ordered = snapshots.OrderBy(s => s.CapturedAtUtc).ThenBy(s => s.Id).ToList();
        var summaries = new List<HistorySummary>();

        for (var i = 1; i < ordered.Count; i++)
        {
            var (before, after) = (ordered[i - 1], ordered[i]);
            if (!window.Covers(after.CapturedAtUtc)) continue;

            if (!string.IsNullOrWhiteSpace(after.Version) && after.Version != before.Version)
            {
                summaries.Add(ActivityText.Summary(
                    ActivityCategory.Pipeline, "version-changed", ActivityTint.Info,
                    idKey: $"version|{after.Id}",
                    headline: $"MusicHoarder updated to {after.Version}",
                    detail: before.Version is null ? null : $"Was {before.Version}",
                    items: [new ActivityItem(null, null, null, null, after.CapturedAtUtc)]));
            }

            if (after.ConfigHash == before.ConfigHash) continue;

            var changes = SnapshotConfigDiff.Diff(before.ConfigJson, after.ConfigJson);
            if (changes.Count == 0) continue;

            summaries.Add(ActivityText.Summary(
                ActivityCategory.Pipeline, "settings-changed", ActivityTint.Info,
                idKey: $"config|{after.Id}",
                headline: changes.Count == 1
                    ? $"Pipeline setting changed: {Describe(changes[0])}"
                    : $"{ActivityText.Plural(changes.Count, "pipeline setting")} changed",
                detail: string.Join(" · ", changes.Take(4).Select(Describe)),
                items: [new ActivityItem(null, null, null, null, after.CapturedAtUtc)]));
        }

        return summaries;
    }

    private static string Describe(ConfigChange change)
    {
        var name = change.Key.Contains('.') ? change.Key[(change.Key.LastIndexOf('.') + 1)..] : change.Key;
        return (change.From, change.To) switch
        {
            (null, var to) => $"{name} set to {to}",
            (var from, null) => $"{name} removed (was {from})",
            var (from, to) => $"{name} {from} → {to}",
        };
    }
}
