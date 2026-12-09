using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.History;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// The global "what has MusicHoarder been doing" feed.
/// <para>
/// It merges one <see cref="IActivitySource"/> per domain — tracks arriving, enrichment, destination
/// writes, lyrics, music videos, artwork, likes, instance sync, curation, and the pipeline itself —
/// into a single time-ordered list of <see cref="HistorySummary"/> entries, sliceable by category.
/// </para>
/// <para>
/// Only the destination-write half reads a purpose-built log
/// (<see cref="LibraryWriteEvent"/>, because a tag diff is unrecoverable after the fact). Every other
/// source <b>derives</b> its entries from the rows the pipeline already writes, which is why the feed
/// is full of real history the moment it ships rather than starting empty. See
/// <see cref="IActivitySource"/> for the trade-off that buys.
/// </para>
/// </summary>
public static class HistoryEndpoints
{
    private const int DefaultTake = 50;
    private const int MaxTake = 200;
    private const int DefaultWindowDays = 30;

    /// <summary>Per-source row budget for one feed request — see <see cref="ActivityWindow"/>.</summary>
    internal const int MaxRowsPerSource = 4000;

    /// <summary>
    /// Upper bound on concurrent activity sources per feed request. Keeps concurrent queries well
    /// below the PostgreSQL connection pool limit under overlapping admin traffic.
    /// </summary>
    internal const int DefaultMaxSourceConcurrency = 5;

    public static IEndpointRouteBuilder MapHistoryEndpoints(this IEndpointRouteBuilder app)
    {
        // Every source reads through the per-user query filter (catalog rows only where narrowed to the
        // caller's own write events), so the demo account sees only its own library's history.
        app.MapGet("/api/history", (
                IDbContextFactory<MusicHoarderDbContext> dbFactory,
                IEnumerable<IActivitySource> sources,
                DateTime? from,
                DateTime? to,
                string? artist,
                string? album,
                string? category,
                bool? problems,
                string? cursor,
                int? take,
                CancellationToken ct) =>
                GetHistory(dbFactory, sources, from, to, artist, album, category, problems, cursor, take, ct))
            .WithName("GetHistory").RequireAdmin().AllowDemoRead();
        return app;
    }

    internal static Task<IResult> GetHistory(
        IDbContextFactory<MusicHoarderDbContext> dbFactory,
        IEnumerable<IActivitySource> sources,
        DateTime? from,
        DateTime? to,
        string? artist,
        string? album,
        string? category,
        bool? problems,
        string? cursor,
        int? take,
        CancellationToken ct,
        int maxConcurrency = DefaultMaxSourceConcurrency)
        => GetHistoryCore(
            dbFactory, sharedDb: null, sources, from, to, artist, album, category, problems, cursor, take,
            Math.Max(1, maxConcurrency), ct);

    /// <summary>Single-context overload retained for unit tests that supply a shared InMemory context.</summary>
    internal static Task<IResult> GetHistory(
        MusicHoarderDbContext db,
        IEnumerable<IActivitySource> sources,
        DateTime? from,
        DateTime? to,
        string? artist,
        string? album,
        string? category,
        bool? problems,
        string? cursor,
        int? take,
        CancellationToken ct)
        => GetHistoryCore(
            dbFactory: null, sharedDb: db, sources, from, to, artist, album, category, problems, cursor, take,
            maxConcurrency: 1, ct);

    private static async Task<IResult> GetHistoryCore(
        IDbContextFactory<MusicHoarderDbContext>? dbFactory,
        MusicHoarderDbContext? sharedDb,
        IEnumerable<IActivitySource> sources,
        DateTime? from,
        DateTime? to,
        string? artist,
        string? album,
        string? category,
        bool? problems,
        string? cursor,
        int? take,
        int maxConcurrency,
        CancellationToken ct)
    {
        var upper = to ?? DateTime.UtcNow;
        var lower = from ?? upper.AddDays(-DefaultWindowDays);
        var pageSize = Math.Clamp(take ?? DefaultTake, 1, MaxTake);
        // Keep the full window upper bound even when a cursor is present: ActivityText.GroupByAlbumDay
        // groups events by UTC day, so mid-day truncation would split existing summaries across pages.
        var window = new ActivityWindow(lower, upper, MaxRowsPerSource);

        var wanted = ActivityFeedPage.ParseCategories(category);
        var (cursorAt, cursorId) = ActivityFeedPage.ParseCursor(cursor);

        // Initial loads (no cursor) run every source so CategoryCounts reflects all categories for the
        // filter chips. Paginated loads with both a valid cursor and a category filter only append more
        // rows for the active categories, so unrelated sources can be skipped.
        var activeSources = cursorAt is not null && wanted is not null
            ? sources.Where(s => s.Categories.Any(wanted.Contains)).ToList()
            : sources.ToList();

        var perSource = new IReadOnlyList<HistorySummary>[activeSources.Count];
        if (dbFactory is not null && activeSources.Count > 1 && maxConcurrency > 1)
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, activeSources.Count),
                new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = ct },
                async (index, token) =>
                {
                    await using var isolatedDb = await dbFactory.CreateDbContextAsync(token);
                    perSource[index] = await activeSources[index].CollectAsync(isolatedDb, window, token);
                });
        }
        else
        {
            for (var i = 0; i < activeSources.Count; i++)
            {
                if (dbFactory is not null)
                {
                    await using var isolatedDb = await dbFactory.CreateDbContextAsync(ct);
                    perSource[i] = await activeSources[i].CollectAsync(isolatedDb, window, ct);
                }
                else if (sharedDb is not null)
                {
                    perSource[i] = await activeSources[i].CollectAsync(sharedDb, window, ct);
                }
                else
                {
                    perSource[i] = await activeSources[i].CollectAsync(window, ct);
                }
            }
        }

        return Results.Ok(ActivityFeedPage.Build(perSource, artist, album, problems, wanted, cursorAt, cursorId, pageSize));
    }

    /// <summary>
    /// Forwards to <see cref="LibraryWriteRollUp.LoadWriteEventsAsync"/> for the Postgres index tests
    /// only, which still call it here. Production code calls <see cref="LibraryWriteRollUp"/> directly;
    /// delete this once those tests do too.
    /// </summary>
    internal static Task<(List<LibraryWriteEvent> Events, Dictionary<int, string?> Titles)> LoadWriteEventsAsync(
        MusicHoarderDbContext db, ActivityWindow window, CancellationToken ct)
        => LibraryWriteRollUp.LoadWriteEventsAsync(db, window, ct);
}

public record HistoryRawChange(
    int? SongId,
    string? TrackTitle,
    string Field,
    string? OldValue,
    string? NewValue,
    bool IsAlbumIdentity,
    DateTime WrittenAtUtc,
    /// <summary>Free-text description for entries that aren't a field diff (a provider name, an error).</summary>
    string? Detail = null);

public record HistorySummary(
    string Id,
    /// <summary>Fine-grained event type — drives the icon. See each source for the values it emits.</summary>
    string Kind,
    /// <summary>Filter bucket. One of <see cref="ActivityCategory"/>.</summary>
    string Category,
    string Headline,
    /// <summary>Optional second line: the provider, the reason, the error.</summary>
    string? Detail,
    /// <summary>One of <see cref="ActivityTint"/>.</summary>
    string Tint,
    string? AlbumArtist,
    string? Album,
    /// <summary>Set when the entry is about exactly one track, so the row can link straight to it.</summary>
    int? SongId,
    string? TrackTitle,
    int TrackCount,
    DateTime LatestWrittenAtUtc,
    Guid? RunId,
    IReadOnlyList<HistoryRawChange> Changes);

public record HistoryFeedResponse(
    IReadOnlyList<HistorySummary> Summaries,
    string? NextCursor,
    /// <summary>Entries (not field writes) matching the current filters in the window.</summary>
    int TotalEventsInWindow,
    /// <summary>Entry count per category before the category filter — the chips' numbers.</summary>
    IReadOnlyDictionary<string, int> CategoryCounts);
