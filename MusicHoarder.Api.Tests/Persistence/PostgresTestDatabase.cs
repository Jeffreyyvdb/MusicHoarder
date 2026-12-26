using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using Npgsql;

namespace MusicHoarder.Api.Tests.Persistence;

/// <summary>
/// A test that needs what only Postgres does (a unique index enforced, a conflict clause), reported as
/// skipped unless <c>MUSICHOARDER_TEST_POSTGRES</c> names a server it may create databases on, e.g.
/// <c>Host=127.0.0.1;Port=5432;Username=postgres;Password=postgres</c>.
/// </summary>
public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(PostgresTestDatabase.ServerConnectionString))
            Skip = $"{PostgresTestDatabase.EnvironmentVariable} is not set";
    }
}

/// <summary><see cref="PostgresFactAttribute"/> for a theory.</summary>
public sealed class PostgresTheoryAttribute : TheoryAttribute
{
    public PostgresTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(PostgresTestDatabase.ServerConnectionString))
            Skip = $"{PostgresTestDatabase.EnvironmentVariable} is not set";
    }
}

/// <summary>A throwaway database migrated to the current schema, dropped on dispose.</summary>
public sealed class PostgresTestDatabase : IAsyncDisposable
{
    public const string EnvironmentVariable = "MUSICHOARDER_TEST_POSTGRES";

    public static string? ServerConnectionString => Environment.GetEnvironmentVariable(EnvironmentVariable);

    private readonly string _connectionString;
    private readonly string _name;

    private PostgresTestDatabase(string name, string connectionString)
    {
        _name = name;
        _connectionString = connectionString;
    }

    // Migrating a fresh database takes seconds and every [PostgresFact] needs one, so the test run migrates
    // one template once and each test gets a copy of it, which Postgres makes in a fraction of a second.
    private static readonly Lazy<Task<string>> MigratedTemplate = new(CreateMigratedTemplateAsync);

    public static async Task<PostgresTestDatabase> CreateAsync()
    {
        var template = await MigratedTemplate.Value;
        var name = $"mh_test_{Guid.NewGuid():N}";
        await ExecuteOnServerAsync($"CREATE DATABASE \"{name}\" TEMPLATE \"{template}\"");
        return new PostgresTestDatabase(name, ConnectionStringFor(name));
    }

    private static async Task<string> CreateMigratedTemplateAsync()
    {
        var name = $"mh_template_{Guid.NewGuid():N}";
        var template = new PostgresTestDatabase(name, ConnectionStringFor(name));
        // Registered before the migration so a template whose migration fails is dropped too. An exception
        // thrown from a ProcessExit handler aborts the test host after it has reported its results.
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                template.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"Could not drop the test template database {name}: {e.Message}");
            }
        };
        await using (var db = template.NewContext())
            await db.Database.MigrateAsync();
        // Postgres copies a template only while nothing is connected to it, and the pool keeps the
        // migration's connection open.
        await using (var pooled = new NpgsqlConnection(template._connectionString))
            NpgsqlConnection.ClearPool(pooled);
        return name;
    }

    private static string ConnectionStringFor(string database) =>
        new NpgsqlConnectionStringBuilder(ServerConnectionString) { Database = database }.ConnectionString;

    private static async Task ExecuteOnServerAsync(string sql)
    {
        await using var server = new NpgsqlConnection(ServerConnectionString);
        await server.OpenAsync();
        await using var command = new NpgsqlCommand(sql, server);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>A context on this database; with <paramref name="log"/>, EF's warnings and errors are written to it.</summary>
    public MusicHoarderDbContext NewContext(ILogger? log = null, params IInterceptor[] interceptors) =>
        new(Options(log, interceptors));

    /// <summary>A context whose tenancy filter is on, scoped to <paramref name="caller"/> as a request's is.</summary>
    public MusicHoarderDbContext NewContextFor(CurrentUser caller, params IInterceptor[] interceptors) =>
        new(Options(null, interceptors), new TestCurrentUserAccessor(caller));

    private DbContextOptions Options(ILogger? log, IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>().UseNpgsql(_connectionString);
        if (log is not null)
            options.LogTo((_, level) => level >= LogLevel.Warning,
                data => log.Log(data.LogLevel, data.EventId, data.ToString(), null, (s, _) => s));
        if (interceptors.Length > 0)
            options.AddInterceptors(interceptors);
        return options.Options;
    }

    /// <summary>For code under test that builds its own contexts.</summary>
    public DbContextOptions ContextOptions => Options(null, []);

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await ExecuteOnServerAsync($"DROP DATABASE IF EXISTS \"{_name}\" WITH (FORCE)");
    }
}
