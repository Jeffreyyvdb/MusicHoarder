using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MusicHoarder.Api.Tests.Persistence;

internal sealed record CapturedQuery(string Sql, List<(string Name, object? Value)> Parameters);

internal class SqlCaptureInterceptor : DbCommandInterceptor
{
    public List<CapturedQuery> Captured { get; } = [];

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Capture(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    protected void Capture(DbCommand command)
    {
        var parameters = new List<(string, object?)>();
        foreach (DbParameter p in command.Parameters)
            parameters.Add((p.ParameterName, p.Value));
        Captured.Add(new CapturedQuery(command.CommandText, parameters));
    }
}

internal static class SqlCapture
{
    public static bool IsSelectFrom(string sql, string tableName) =>
        sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
        && sql.Contains($"\nFROM \"{tableName}\" AS", StringComparison.Ordinal);

    public static async Task<(List<string> NodeTypes, List<string> IndexNames, long ActualRows, string Json)> ExplainAsync(
        PostgresTestDatabase pg, CapturedQuery query, bool analyze = true)
    {
        await using var explainDb = pg.NewContext();
        await explainDb.Database.OpenConnectionAsync();
        await using var cmd = explainDb.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = (analyze ? "EXPLAIN (ANALYZE, FORMAT JSON) " : "EXPLAIN (FORMAT JSON) ") + query.Sql;
        foreach (var (name, value) in query.Parameters)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }

        var json = (string)(await cmd.ExecuteScalarAsync())!;
        var nodeTypes = new List<string>();
        var indexNames = new List<string>();
        long actualRows = 0;

        using var doc = JsonDocument.Parse(json);
        foreach (var root in doc.RootElement.EnumerateArray())
        {
            if (root.TryGetProperty("Plan", out var plan))
            {
                if (plan.TryGetProperty("Actual Rows", out var rows))
                    actualRows = rows.GetInt64();
                Walk(plan, nodeTypes, indexNames);
            }
        }

        return (nodeTypes, indexNames, actualRows, json);

        static void Walk(JsonElement node, List<string> types, List<string> indexes)
        {
            if (node.TryGetProperty("Node Type", out var typeProp) && typeProp.GetString() is { } t)
                types.Add(t);
            if (node.TryGetProperty("Index Name", out var idxProp) && idxProp.GetString() is { } idx)
                indexes.Add(idx);
            if (node.TryGetProperty("Plans", out var children))
            {
                foreach (var child in children.EnumerateArray())
                    Walk(child, types, indexes);
            }
        }
    }
}
