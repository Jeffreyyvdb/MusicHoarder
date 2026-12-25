using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Persistence;

/// <summary>
/// A deploy starts the new version, which migrates the database, while the old one is still serving
/// (<c>start-first</c> in ComposeFileExtensions.cs), and a failed deploy goes back to the old one. So
/// a migration may add to the schema but not take away what the running version reads or writes.
/// </summary>
public class MigrationRulesTests
{
    // Migrations up to here were applied before the rule existed.
    private const string LastUnchecked = "20261223214128_AddUserDeletionRequestedAt";

    private static readonly Regex BreakingSql = new(
        @"\b(DROP\s+(TABLE|COLUMN|VIEW|FUNCTION|TYPE|SCHEMA)|RENAME\s+(TO|COLUMN)|SET\s+NOT\s+NULL|ALTER\s+COLUMN\s+\S+\s+(SET\s+DATA\s+)?TYPE)\b",
        RegexOptions.IgnoreCase);

    [Fact]
    public void A_new_migration_keeps_the_version_it_replaces_working()
    {
        using var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseNpgsql("Host=unused").Options);
        var migrations = db.GetService<IMigrationsAssembly>();

        Assert.Contains(LastUnchecked, migrations.Migrations.Keys);
        var broken = migrations.Migrations
            .Where(m => string.CompareOrdinal(m.Key, LastUnchecked) > 0)
            .Where(m => m.Value.GetCustomAttribute<BreaksRunningVersionAttribute>() is null)
            .SelectMany(m => Breaks(migrations.CreateMigration(m.Value, db.Database.ProviderName!).UpOperations)
                .Select(what => $"{m.Key}: {what}"))
            .ToList();

        Assert.True(
            broken.Count == 0,
            "These migrations break the version that is still running while a deploy applies them:\n  "
            + string.Join("\n  ", broken)
            + "\nSpread the change over two deploys: first add the new column (nullable or with a default) and stop "
            + "using the old one, then remove it in a later release, with [BreaksRunningVersion(\"why it is safe\")] "
            + "on that migration.");
    }

    /// <summary>
    /// EF writes the whole model, about 4,500 lines, into every migration, and each build compiles all of
    /// them. Only the newest two, and those of migrations that change rows or alter a column, are ever read again.
    /// </summary>
    [Fact]
    public void Old_migrations_do_not_carry_their_model_snapshot()
    {
        const int Allowed = 25;
        using var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseNpgsql("Host=unused").Options);

        var carrying = db.GetService<IMigrationsAssembly>().Migrations.Values.Count(migration =>
            migration.GetMethod("BuildTargetModel", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly) is not null);

        Assert.True(carrying <= Allowed, $"{carrying} migrations carry a snapshot. Run: bash scripts/trim-migration-snapshots.sh");
    }

    [Fact]
    public void The_rule_tells_a_breaking_change_from_an_addition()
    {
        var breaking = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        breaking.DropColumn("A", "T");
        breaking.DropTable("T");
        breaking.RenameColumn("A", "T", "B");
        breaking.RenameTable("T", newName: "U");
        breaking.AddColumn<int>("C", "T", nullable: false);
        breaking.AlterColumn<string>("D", "T", nullable: false, oldClrType: typeof(string), oldNullable: true);
        breaking.AlterColumn<long>("E", "T", type: "bigint", oldClrType: typeof(int), oldType: "integer");
        breaking.AlterColumn<string>("F", "T", maxLength: 10, oldClrType: typeof(string));
        breaking.Sql("alter table \"T\" drop column \"A\"");
        Assert.All(breaking.Operations, operation => Assert.Single(Breaks([operation])));

        var adding = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        adding.AddColumn<int>("A", "T", nullable: true);
        adding.AddColumn<int>("B", "T", nullable: false, defaultValue: 0);
        adding.AddColumn<DateTime>("C", "T", nullable: false, defaultValueSql: "now()");
        adding.AlterColumn<string>("D", "T", nullable: true, oldClrType: typeof(string), oldNullable: false);
        adding.CreateIndex("IX", "T", "A");
        adding.DropIndex("IX", "T");
        adding.Sql("update \"T\" set \"A\" = 1");
        Assert.Empty(Breaks(adding.Operations));
    }

    private static IEnumerable<string> Breaks(IEnumerable<MigrationOperation> operations) =>
        operations.Select(Break).OfType<string>();

    private static string? Break(MigrationOperation operation) => operation switch
    {
        DropColumnOperation o => $"drops the column {o.Table}.{o.Name}",
        DropTableOperation o => $"drops the table {o.Name}",
        RenameColumnOperation o => $"renames the column {o.Table}.{o.Name}",
        RenameTableOperation o => $"renames the table {o.Name}",
        AddColumnOperation { IsNullable: false, DefaultValue: null, DefaultValueSql: null, ComputedColumnSql: null } o =>
            $"adds the required column {o.Table}.{o.Name} without a default, so the running version's inserts fail",
        AlterColumnOperation o when !o.IsNullable && o.OldColumn.IsNullable => $"makes {o.Table}.{o.Name} required",
        AlterColumnOperation o when o.ClrType != o.OldColumn.ClrType || o.ColumnType != o.OldColumn.ColumnType =>
            $"changes the type of {o.Table}.{o.Name}",
        AlterColumnOperation { MaxLength: { } max } o when max < (o.OldColumn.MaxLength ?? int.MaxValue) =>
            $"shortens {o.Table}.{o.Name}",
        SqlOperation o when BreakingSql.Match(o.Sql) is { Success: true } match => $"runs SQL with '{match.Value}'",
        _ => null,
    };
}
