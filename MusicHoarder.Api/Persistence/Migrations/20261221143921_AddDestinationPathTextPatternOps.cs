using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <summary>
/// Rebuilds IX_Songs_DestinationPath concurrently with text_pattern_ops outside EF's migration
/// transaction so prefix queries (StartsWith / LIKE 'prefix%') use an index scan without blocking
/// writes to Songs during upgrade.
/// </summary>
public partial class _20261221143921_AddDestinationPathTextPatternOps : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // A failed concurrent build can leave an invalid index with this name. Drop it before
        // creating the index again so a retry cannot silently leave the index unusable.
        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_Songs_DestinationPath";""",
            suppressTransaction: true);
        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY "IX_Songs_DestinationPath" ON "Songs" ("DestinationPath" text_pattern_ops);""",
            suppressTransaction: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_Songs_DestinationPath";""",
            suppressTransaction: true);
        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY "IX_Songs_DestinationPath" ON "Songs" ("DestinationPath");""",
            suppressTransaction: true);
    }
}
