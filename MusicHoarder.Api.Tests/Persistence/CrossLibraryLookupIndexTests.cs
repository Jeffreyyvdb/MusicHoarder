using System.Text;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Persistence;

/// <summary>
/// The hosted lookups compare a normalized ISRC, and Postgres uses an expression index only for the very
/// expression EF sends. A change in how EF translates it would silently bring back the full scan.
/// </summary>
public sealed class CrossLibraryLookupIndexTests
{
    [PostgresFact]
    public async Task The_normalized_isrc_lookups_use_their_indexes()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        string[] isrcs = ["USABC1200001"];

        var songs = await PlanAsync(db, db.Songs.IgnoreQueryFilters()
            .Where(s => s.Isrc != null && isrcs.Contains(s.Isrc.Trim().ToUpper().Replace("-", "")))
            .Select(s => s.Id));
        var requests = await PlanAsync(db, db.WishlistItems.IgnoreQueryFilters()
            .Where(w => w.Isrc != null && isrcs.Contains(w.Isrc.Trim().ToUpper().Replace("-", "")))
            .Select(w => w.Id));

        // The condition has to be on the index: with another expression Postgres still reads the whole partial index.
        Assert.Matches(@"IX_Songs_NormalizedIsrc.*\n\s*Index Cond:.*replace", songs);
        Assert.Matches(@"IX_WishlistItems_NormalizedIsrc.*\n\s*Index Cond:.*replace", requests);
    }

    private static async Task<string> PlanAsync(MusicHoarderDbContext db, IQueryable<int> query)
    {
        await db.Database.OpenConnectionAsync();
        await using var command = query.CreateDbCommand();
        // The tables are empty, so the planner would scan them whatever indexes there are.
        command.CommandText = $"SET enable_seqscan = off; EXPLAIN {command.CommandText}";
        var plan = new StringBuilder();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            plan.AppendLine(reader.GetString(0));
        return plan.ToString();
    }
}
