using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Persistence;

/// <summary>
/// Deleting an account must reach every table that names one. A new table with an account's id fails here
/// until somebody decides what happens to it, and until its migration installs the guard.
/// </summary>
public class DeletedAccountGuardTests
{
    private static IModel Model()
    {
        using var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseNpgsql("Host=unused").Options);
        return db.GetService<IDesignTimeModel>().Model;
    }

    [Fact]
    public void Every_table_with_an_account_id_is_erased_or_kept_for_a_stated_reason()
    {
        var named = Model().GetEntityTypes().Where(e => DeletedAccountGuard.AccountIds(e).Count > 0).Select(e => e.ClrType).ToList();
        var decided = AccountEraser.Erased.Concat(AccountEraser.Kept.Keys).ToList();

        Assert.True(named.Count > 40);
        var undecided = named.Except(decided).Select(t => t.Name).Order().ToList();
        Assert.True(
            undecided.Count == 0,
            $"Deleting an account does not say what happens to: {string.Join(", ", undecided)}. Add each to the steps "
            + "of AccountEraser, or to AccountEraser.Kept with the reason its rows have to stay.");
        Assert.Empty(decided.Except(named));
        Assert.Equal(decided.Count, decided.Distinct().Count());
        Assert.All(AccountEraser.Kept.Values, reason => Assert.False(string.IsNullOrWhiteSpace(reason)));
    }

    [Fact]
    public void Every_other_reference_to_an_account_follows_the_naming_the_guard_goes_by()
    {
        var odd = Model().GetEntityTypes()
            .SelectMany(e => e.GetForeignKeys())
            .Where(fk => fk.PrincipalEntityType.ClrType == typeof(User))
            .SelectMany(fk => fk.Properties)
            .Where(p => !p.Name.EndsWith("UserId", StringComparison.Ordinal))
            .Select(p => $"{p.DeclaringType.DisplayName()}.{p.Name}");

        Assert.Empty(odd);
    }

    [PostgresFact]
    public async Task The_newest_migration_installed_the_guard_on_every_such_table()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await using var db = pg.NewContext();
        var installed = (await db.Database.SqlQuery<string>(
            $"""
            SELECT c.relname || '|' || p.proname || '|' || replace(p.prosrc, E'\r', '') AS "Value"
            FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid JOIN pg_proc p ON p.oid = t.tgfoid
            WHERE t.tgname = {DeletedAccountGuard.TriggerName}
            """).ToListAsync()).ToHashSet();

        var missing = DeletedAccountGuard.Tables(Model())
            .Where(t => !installed.Contains(
                $"{t.Table}|{DeletedAccountGuard.FunctionName(t.Columns)}|{DeletedAccountGuard.FunctionBody(t.Columns).ReplaceLineEndings("\n")}"))
            .Select(t => DeletedAccountGuard.InstallSql(t.Table, t.Columns))
            .ToList();

        Assert.True(missing.Count == 0, "Add a migration that runs:\n" + string.Join("\n", missing));
    }

    /// <summary>The three update triggers: running their SQL again on a migrated database changes none of them.</summary>
    [PostgresFact]
    public async Task The_newest_migration_installed_the_update_triggers_as_they_are_written_here()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await using var db = pg.NewContext();
        var installed = await ReadAsync();
        Assert.Equal(["ChatParticipants", "Songs", "Users"], installed.Select(t => t.Split('|')[0]));

        await db.Database.ExecuteSqlRawAsync(DeletedAccountGuard.KeptRowsSql);

        Assert.Equal(await ReadAsync(), installed);

        Task<List<string>> ReadAsync() => db.Database.SqlQuery<string>(
            $"""
            SELECT c.relname || '|' || pg_get_triggerdef(t.oid) || '|' || replace(p.prosrc, E'\r', '') AS "Value"
            FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid JOIN pg_proc p ON p.oid = t.tgfoid
            WHERE t.tgname IN ('DeletedAccountSongs', 'DeletedAccountChats', 'DeletedAccountStays')
            ORDER BY c.relname
            """).ToListAsync();
    }
}
