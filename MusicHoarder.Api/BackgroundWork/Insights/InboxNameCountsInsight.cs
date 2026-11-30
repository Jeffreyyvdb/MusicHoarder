using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.BackgroundWork.Charts;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.BackgroundWork.Insights;

/// <summary>
/// The refresher behind the Inbox's Artist names and Album names counts. Reads the caller's stored
/// row through the ambient filter; nothing here runs a detection.
/// </summary>
public sealed class InboxNameCountsInsight(
    MusicHoarderDbContext db,
    BackgroundWorkStatus status,
    TimeProvider time) : IBackgroundJobInsight
{
    public string Id => BackgroundJobIds.InboxNameCounts;

    private sealed record Data(DateTime Now, InboxNameCountSnapshot? Row);

    private async Task<Data> LoadAsync(CancellationToken ct)
        => new(time.GetUtcNow().UtcDateTime, await db.InboxNameCounts.AsNoTracking().FirstOrDefaultAsync(ct));

    public async Task<BackgroundJobSummaryDto> SummarizeAsync(CancellationToken ct)
        => Summarize(await LoadAsync(ct));

    private BackgroundJobSummaryDto Summarize(Data d)
        => BackgroundJobSummaries.Build(
            BackgroundJobDefinitions.InboxNameCounts,
            null,
            status.Get(Id),
            d.Row?.ComputedAtUtc,
            new BackgroundHeadlineDto(
                (d.Row?.Artists ?? 0) + (d.Row?.Albums ?? 0), null, BackgroundFormat.Count,
                "name suggestions waiting in the Inbox", null, null),
            TimeBuckets.DailyCounts(d.Now, TimeBuckets.TrendDays, d.Row is null ? [] : [d.Row.ComputedAtUtc]),
            "day of the latest recount",
            "Counts match the library.");

    public async Task<BackgroundJobDetailDto> DescribeAsync(CancellationToken ct)
    {
        var d = await LoadAsync(ct);
        var panels = new List<BackgroundPanelDto>
        {
            new FiguresPanelDto("Stored counts", "What the Inbox shows beside its two name queues.",
            [
                BackgroundPanels.Count("Artist names", d.Row?.Artists ?? 0, "spelling clusters and combined credits"),
                BackgroundPanels.Count("Album names", d.Row?.Albums ?? 0, "split albums and duplicate-name pairs"),
                BackgroundPanels.Moment("Last recount", d.Row?.ComputedAtUtc, "recounted when a name they depend on changed"),
            ]),
        };
        return new BackgroundJobDetailDto(Summarize(d), panels);
    }
}
