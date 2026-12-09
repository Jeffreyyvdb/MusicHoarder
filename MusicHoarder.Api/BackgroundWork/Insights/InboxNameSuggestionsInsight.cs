using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.BackgroundWork.Charts;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.BackgroundWork.Insights;

/// <summary>
/// The refresher behind the Inbox's Artist names and Album names suggestions. Reads the caller's
/// stored rows through the ambient filter; nothing here runs a detection.
/// </summary>
public sealed class InboxNameSuggestionsInsight(
    MusicHoarderDbContext db,
    BackgroundWorkStatus status,
    TimeProvider time) : IBackgroundJobInsight
{
    private static readonly (InboxNameSuggestionKind Kind, string Label, string Sublabel)[] Kinds =
    [
        (InboxNameSuggestionKind.ArtistSpelling, "Artist spellings", "Artist names"),
        (InboxNameSuggestionKind.CombinedCredit, "Combined credits", "Artist names"),
        (InboxNameSuggestionKind.AlbumPair, "Album title pairs", "Album names"),
        (InboxNameSuggestionKind.SplitAlbum, "Split albums", "Album names"),
    ];

    public string Id => BackgroundJobIds.InboxNameSuggestions;

    private sealed record Data(DateTime Now, DateTime? DetectedAtUtc, Dictionary<InboxNameSuggestionKind, int> PerKind);

    private async Task<Data> LoadAsync(MusicHoarderDbContext context, CancellationToken ct)
    {
        var detectedAt = await context.InboxNameSuggestionSets.AsNoTracking()
            .Select(s => (DateTime?)s.ComputedAtUtc)
            .FirstOrDefaultAsync(ct);
        var perKind = await context.InboxNameSuggestions.AsNoTracking()
            .GroupBy(r => r.Kind)
            .Select(g => new { Kind = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Kind, g => g.Count, ct);
        return new Data(time.GetUtcNow().UtcDateTime, detectedAt, perKind);
    }

    public Task<BackgroundJobSummaryDto> SummarizeAsync(CancellationToken ct)
        => SummarizeAsync(db, ct);

    public async Task<BackgroundJobSummaryDto> SummarizeAsync(MusicHoarderDbContext context, CancellationToken ct)
        => Summarize(await LoadAsync(context, ct));

    private BackgroundJobSummaryDto Summarize(Data d)
        => BackgroundJobSummaries.Build(
            BackgroundJobDefinitions.InboxNameSuggestions,
            null,
            status.Get(Id),
            d.DetectedAtUtc,
            new BackgroundHeadlineDto(
                d.PerKind.Values.Sum(), null, BackgroundFormat.Count,
                "name suggestions waiting in the Inbox", null, null),
            TimeBuckets.DailyCounts(d.Now, TimeBuckets.TrendDays, d.DetectedAtUtc is { } at ? [at] : []),
            "day of the latest detection",
            d.DetectedAtUtc is null
                ? "Nothing detected yet: the first look at the Inbox's name pages detects."
                : "Suggestions match the library.");

    public async Task<BackgroundJobDetailDto> DescribeAsync(CancellationToken ct)
    {
        var d = await LoadAsync(db, ct);
        var panels = new List<BackgroundPanelDto>
        {
            new FiguresPanelDto("Stored suggestions", "What the Inbox's Artist names and Album names pages list.",
            [
                .. Kinds.Select(k => BackgroundPanels.Count(k.Label, d.PerKind.GetValueOrDefault(k.Kind), k.Sublabel)),
                BackgroundPanels.Moment("Last detection", d.DetectedAtUtc, "found again when a name they depend on changed"),
            ]),
        };
        return new BackgroundJobDetailDto(Summarize(d), panels);
    }
}
