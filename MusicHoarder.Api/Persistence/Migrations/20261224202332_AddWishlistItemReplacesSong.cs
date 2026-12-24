using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261224202332_AddWishlistItemReplacesSong : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "ReplacesSongId",
            table: "WishlistItems",
            type: "integer",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_WishlistItems_OwnerUserId_ReplacesSongId",
            table: "WishlistItems",
            columns: new[] { "OwnerUserId", "ReplacesSongId" },
            filter: "\"ReplacesSongId\" IS NOT NULL");

        // Replacements asked for before this column and still on their way.
        migrationBuilder.Sql(
            """
            UPDATE "WishlistItems" w SET "ReplacesSongId" = r."SongId"
            FROM (
              SELECT DISTINCT ON ("WishlistItemId") "WishlistItemId", "OwnerUserId", "SongId", "ReplacementRequested"
              FROM "SongReports" WHERE "RemovedAtUtc" IS NOT NULL AND "WishlistItemId" IS NOT NULL
              ORDER BY "WishlistItemId", "Id" DESC) r
            WHERE w."Id" = r."WishlistItemId" AND w."OwnerUserId" = r."OwnerUserId"
              AND r."ReplacementRequested" AND w."DownloadedSongId" IS NULL;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_WishlistItems_OwnerUserId_ReplacesSongId",
            table: "WishlistItems");

        migrationBuilder.DropColumn(
            name: "ReplacesSongId",
            table: "WishlistItems");
    }
}
