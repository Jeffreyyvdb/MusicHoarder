using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <summary>
/// Builds IX_Songs_OwnerUserId_SourcePath_Active_Prefix concurrently with text_pattern_ops
/// outside EF's migration transaction so owner-scoped SourcePath prefix queries (StartsWith /
/// LIKE 'prefix%') use an index scan without blocking writes to Songs during upgrade.
/// </summary>
public partial class _20261223113026_AddSourcePathTextPatternOpsIndex : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // A failed concurrent build can leave an invalid index with this name. Drop it before
        // creating the index again so a retry cannot silently leave the index unusable.
        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_Songs_OwnerUserId_SourcePath_Active_Prefix";""",
            suppressTransaction: true);
        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY "IX_Songs_OwnerUserId_SourcePath_Active_Prefix" ON "Songs" ("OwnerUserId", "SourcePath" text_pattern_ops) WHERE "DeletedAtUtc" IS NULL;""",
            suppressTransaction: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_Songs_OwnerUserId_SourcePath_Active_Prefix";""",
            suppressTransaction: true);
    }
}
