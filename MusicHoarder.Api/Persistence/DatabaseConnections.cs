using Npgsql;

namespace MusicHoarder.Api.Persistence;

/// <summary>
/// How the API holds its database connections, where the connection string does not say.
/// </summary>
public static class DatabaseConnections
{
    /// <summary>
    /// Connections kept open while nobody uses the app. Npgsql closes the ones idle for five minutes,
    /// down to none, so the first page after a quiet spell opened one for every request it sent. On a
    /// busy host nothing a request waits for is slower: over a week in production, one new connection
    /// in twenty took more than four seconds.
    ///
    /// <para>
    /// About what one page load uses at once next to the background jobs. An idle connection costs
    /// Postgres a few megabytes, and its default limit is 100 for everything that connects.
    /// </para>
    /// </summary>
    internal const int KeptOpen = 16;

    /// <summary>
    /// Statements each connection keeps prepared, the most used ones, from their fifth use on. The
    /// statements EF writes for one song take Postgres longer to plan than to run.
    ///
    /// <para>
    /// Adding a column leaves them valid, because EF names its columns. A migration that changes a
    /// column's type under a running API fails each such statement once per connection ("cached plan
    /// must not change result type"), after which Npgsql prepares it again.
    /// </para>
    /// </summary>
    internal const int KeptPrepared = 100;

    /// <summary>The connection string with the two set, each unless the string sets it itself.</summary>
    public static string? Tuned(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            return connectionString;
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (!builder.Pooling)
            return connectionString;
        if (!builder.ShouldSerialize("Minimum Pool Size"))
            builder.MinPoolSize = Math.Min(KeptOpen, builder.MaxPoolSize);
        if (!builder.ShouldSerialize("Max Auto Prepare"))
            builder.MaxAutoPrepare = KeptPrepared;
        return builder.ConnectionString;
    }
}
