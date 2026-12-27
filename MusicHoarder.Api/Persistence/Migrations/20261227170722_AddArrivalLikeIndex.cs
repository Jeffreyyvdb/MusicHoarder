using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261227170722_AddArrivalLikeIndex : Migration
{
    private const string Name = "IX_WishlistItems_OwnerUserId_LikeOnArrivalAtUtc";

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // A failed concurrent build leaves an invalid index with this name; a retry must replace it.
        migrationBuilder.Sql($"""DROP INDEX CONCURRENTLY IF EXISTS "{Name}";""", suppressTransaction: true);
        migrationBuilder.Sql(
            $"""CREATE INDEX CONCURRENTLY "{Name}" ON "WishlistItems" ("OwnerUserId", "LikeOnArrivalAtUtc") WHERE "LikeOnArrivalAtUtc" IS NOT NULL;""",
            suppressTransaction: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql($"""DROP INDEX CONCURRENTLY IF EXISTS "{Name}";""", suppressTransaction: true);
}
