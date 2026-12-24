using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using MusicHoarder.Api.Auth;

namespace MusicHoarder.Api.Persistence;

/// <summary>
/// Triggers that keep a deleted account empty (<see cref="AccountEraser"/>). A sync, a download or a request
/// that was already running when the account was deleted still holds its id and rows, and would write them
/// back. Checking in each of those writers would leave a gap between the check and the save, and miss the
/// next writer somebody adds, so Postgres refuses the row instead.
/// <list type="bullet">
/// <item>Every table with an account's id on it drops a new row of a deleted account. The trigger takes the
/// account's row with a key share lock, which waits for a deletion that is running, and a deletion waits for
/// the rows added before it. EF reports a dropped row as a <see cref="DbUpdateConcurrencyException"/>.</item>
/// <item><c>Songs</c> and <c>ChatParticipants</c> are kept, so an update may not bring a deleted account's song
/// back or put a like, a play or a read time on one.</item>
/// <item><c>Users</c>: a deleted account's row no longer changes.</item>
/// </list>
/// <b>What a database runs is what its newest migration installed</b>, not this file. A migration that adds a
/// table with an account's id runs <see cref="InstallSql(string, IReadOnlyList{string})"/> for it, pasted as a
/// literal; <c>DeletedAccountGuardTests</c> compares and prints what is missing.
/// </summary>
public static class DeletedAccountGuard
{
    public const string TriggerName = "DeletedAccountGuard";

    /// <summary>Written by the deletion itself, about the account it deletes.</summary>
    private static readonly Type[] Unguarded = [typeof(DeletedAccountSession)];

    /// <summary>Every property that holds an account's id, by the naming all of them follow.</summary>
    public static IReadOnlyList<IProperty> AccountIds(IEntityType entity) =>
        [.. entity.GetProperties().Where(p =>
            (Nullable.GetUnderlyingType(p.ClrType) ?? p.ClrType) == typeof(Guid)
            && p.Name.EndsWith("UserId", StringComparison.Ordinal))];

    /// <summary>The guarded tables, each with its account columns.</summary>
    public static IReadOnlyList<(string Table, IReadOnlyList<string> Columns)> Tables(IModel model) =>
        [.. model.GetEntityTypes()
            .Where(e => !Unguarded.Contains(e.ClrType))
            .Select(e => (Table: e.GetTableName()!, Columns: (IReadOnlyList<string>)
                [.. AccountIds(e).Select(p => p.GetColumnName()).Order(StringComparer.Ordinal)]))
            .Where(t => t.Columns.Count > 0)
            .OrderBy(t => t.Table, StringComparer.Ordinal)];

    public static string FunctionName(IReadOnlyList<string> columns) => $"{TriggerName}_{string.Join('_', columns)}";

    /// <summary>
    /// The row is locked first and looked at afterwards: a condition on <c>DeletedAtUtc</c> in the locking
    /// query would be judged before the wait, on the account as it was.
    /// </summary>
    public static string FunctionBody(IReadOnlyList<string> columns) =>
        $"""

        DECLARE
          gone boolean;
        BEGIN
          SELECT bool_or(account."DeletedAtUtc" IS NOT NULL) INTO gone FROM (
            SELECT "DeletedAtUtc" FROM "Users"
            WHERE "Id" IN ({string.Join(", ", columns.Select(c => $"NEW.\"{c}\""))})
            ORDER BY "Id" FOR KEY SHARE) account;
          IF gone THEN
            RETURN NULL;
          END IF;
          RETURN NEW;
        END

        """;

    /// <summary>Creates or replaces the function for these columns. Safe to run again.</summary>
    public static string FunctionSql(IReadOnlyList<string> columns) =>
        $"""
        CREATE OR REPLACE FUNCTION "{FunctionName(columns)}"() RETURNS trigger LANGUAGE plpgsql
          SET search_path FROM CURRENT AS $guard${FunctionBody(columns)}$guard$;
        """;

    public static string TriggerSql(string table, IReadOnlyList<string> columns) =>
        $"""
        DROP TRIGGER IF EXISTS "{TriggerName}" ON "{table}";
        CREATE TRIGGER "{TriggerName}" BEFORE INSERT ON "{table}"
          FOR EACH ROW EXECUTE FUNCTION "{FunctionName(columns)}"();
        """;

    /// <summary>What a migration adding one guarded table runs.</summary>
    public static string InstallSql(string table, IReadOnlyList<string> columns) =>
        FunctionSql(columns) + "\n" + TriggerSql(table, columns);

    /// <summary>
    /// The update triggers. They take no lock: the deletion writes every one of these rows itself, so an update
    /// either came first and was overwritten, or waited for the deletion and sees it here.
    /// </summary>
    public const string KeptRowsSql =
        """
        CREATE OR REPLACE FUNCTION "DeletedAccountSongs"() RETURNS trigger LANGUAGE plpgsql
          SET search_path FROM CURRENT AS $guard$
        BEGIN
          IF EXISTS (SELECT 1 FROM "Users" WHERE "Id" = NEW."OwnerUserId" AND "DeletedAtUtc" IS NOT NULL) THEN
            NEW."DeletedAtUtc" := OLD."DeletedAtUtc";
            NEW."LikedAtUtc" := NULL;
            NEW."PlayCount" := 0;
            NEW."LastPlayedAtUtc" := NULL;
            NEW."LikeLastSyncedValue" := NULL;
            NEW."LikeLastSyncedTarget" := NULL;
          END IF;
          RETURN NEW;
        END
        $guard$;
        DROP TRIGGER IF EXISTS "DeletedAccountSongs" ON "Songs";
        CREATE TRIGGER "DeletedAccountSongs" BEFORE UPDATE ON "Songs"
          FOR EACH ROW WHEN (OLD."DeletedAtUtc" IS NOT NULL AND (NEW."DeletedAtUtc" IS NULL
            OR NEW."LikedAtUtc" IS NOT NULL OR NEW."PlayCount" <> 0 OR NEW."LastPlayedAtUtc" IS NOT NULL
            OR NEW."LikeLastSyncedValue" IS NOT NULL OR NEW."LikeLastSyncedTarget" IS NOT NULL))
          EXECUTE FUNCTION "DeletedAccountSongs"();

        CREATE OR REPLACE FUNCTION "DeletedAccountChats"() RETURNS trigger LANGUAGE plpgsql
          SET search_path FROM CURRENT AS $guard$
        BEGIN
          IF EXISTS (SELECT 1 FROM "Users" WHERE "Id" = NEW."UserId" AND "DeletedAtUtc" IS NOT NULL) THEN
            NEW."LastReadAtUtc" := NULL;
          END IF;
          RETURN NEW;
        END
        $guard$;
        DROP TRIGGER IF EXISTS "DeletedAccountChats" ON "ChatParticipants";
        CREATE TRIGGER "DeletedAccountChats" BEFORE UPDATE ON "ChatParticipants"
          FOR EACH ROW WHEN (NEW."LastReadAtUtc" IS NOT NULL) EXECUTE FUNCTION "DeletedAccountChats"();

        CREATE OR REPLACE FUNCTION "DeletedAccountStays"() RETURNS trigger LANGUAGE plpgsql AS $guard$
        BEGIN
          RETURN OLD;
        END
        $guard$;
        DROP TRIGGER IF EXISTS "DeletedAccountStays" ON "Users";
        CREATE TRIGGER "DeletedAccountStays" BEFORE UPDATE ON "Users"
          FOR EACH ROW WHEN (OLD."DeletedAtUtc" IS NOT NULL) EXECUTE FUNCTION "DeletedAccountStays"();
        """;

    /// <summary>All of it, for a database that has none.</summary>
    public static string InstallSql(IModel model)
    {
        var tables = Tables(model);
        return string.Join("\n", tables
            .Select(t => t.Columns).DistinctBy(FunctionName).Select(FunctionSql)
            .Concat(tables.Select(t => TriggerSql(t.Table, t.Columns)))
            .Append(KeptRowsSql));
    }
}
