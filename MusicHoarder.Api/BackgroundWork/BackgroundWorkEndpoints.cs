using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.BackgroundWork.Charts;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.BackgroundWork;

public static class BackgroundWorkEndpoints
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Upper bound on concurrent background job insight providers per summary refresh. Keeps
    /// concurrent queries well below the PostgreSQL connection pool limit under overlapping polls.
    /// </summary>
    internal const int DefaultMaxProviderConcurrency = 5;

    public static IEndpointRouteBuilder MapBackgroundWorkEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/background-work", (
                IDbContextFactory<MusicHoarderDbContext> dbFactory,
                IEnumerable<IBackgroundJobInsight> insights,
                ILogger<IBackgroundJobInsight> logger,
                BackgroundWorkMetrics metrics,
                ICurrentUserAccessor currentUser,
                CancellationToken ct) => GetSummaries(metrics, currentUser, dbFactory, insights, logger, ct))
            .WithName("GetBackgroundWork").RequireAdmin();
        app.MapGet("/api/background-work/{id}", GetDetail).WithName("GetBackgroundJob").RequireAdmin();
        return app;
    }

    internal static async Task<IResult> GetSummaries(
        BackgroundWorkMetrics metrics,
        ICurrentUserAccessor currentUser,
        IDbContextFactory<MusicHoarderDbContext> dbFactory,
        IEnumerable<IBackgroundJobInsight> insights,
        ILogger<IBackgroundJobInsight> logger,
        CancellationToken ct)
    {
        var snapshot = await metrics.ReadForAsync(
            currentUser.UserId, () => ReadSummariesAsync(dbFactory, insights, logger, ct));
        return Results.Json(
            new BackgroundWorkSummaryDto(snapshot.ReadAtUtc, [.. snapshot.Jobs.Select(j => j.Summary)]), Json);
    }

    /// <summary>
    /// Every job's row in the Pipeline page's order. One job that cannot be read becomes an "unknown" row
    /// instead of blanking the list, flagged so the metrics do not export its placeholder figures as real
    /// ones. The endpoint and the metrics sampler both call this, so the page and the gauges cannot disagree.
    /// </summary>
    internal static async Task<IReadOnlyList<BackgroundJobRead>> ReadSummariesAsync(
        IDbContextFactory<MusicHoarderDbContext> dbFactory,
        IEnumerable<IBackgroundJobInsight> insights,
        ILogger logger,
        CancellationToken ct,
        int maxConcurrency = DefaultMaxProviderConcurrency)
    {
        var byId = insights.ToDictionary(i => i.Id);
        var ordered = new List<(string Id, IBackgroundJobInsight Insight)>(BackgroundJobIds.All.Count);
        foreach (var id in BackgroundJobIds.All)
        {
            if (byId.TryGetValue(id, out var insight))
                ordered.Add((id, insight));
        }

        var results = new BackgroundJobRead[ordered.Count];

        await Parallel.ForEachAsync(
            Enumerable.Range(0, ordered.Count),
            new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = ct },
            async (index, token) =>
            {
                var (id, insight) = ordered[index];
                try
                {
                    await using var isolatedDb = await dbFactory.CreateDbContextAsync(token);
                    results[index] = new BackgroundJobRead(
                        await insight.SummarizeAsync(isolatedDb, token), Readable: true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Background work: could not summarize job {JobId}", id);
                    results[index] = new BackgroundJobRead(Unreadable(id), Readable: false);
                }
            });

        return results;
    }

    internal static async Task<IResult> GetDetail(
        string id,
        IEnumerable<IBackgroundJobInsight> insights,
        CancellationToken ct)
    {
        var insight = insights.FirstOrDefault(i => i.Id == id);
        if (insight is null)
            return Results.NotFound();
        return Results.Json(await insight.DescribeAsync(ct), Json);
    }

    private static BackgroundJobSummaryDto Unreadable(string id)
    {
        var definition = BackgroundJobDefinitions.All.First(d => d.Id == id);
        return new BackgroundJobSummaryDto(
            id, definition.Title, definition.Description,
            BackgroundJobState.Unknown, "This job's figures could not be read.", null, null,
            new BackgroundHeadlineDto(0, null, BackgroundFormat.Count, "", null, null),
            new double[TimeBuckets.TrendDays], "");
    }
}

internal sealed record BackgroundJobRead(BackgroundJobSummaryDto Summary, bool Readable);
