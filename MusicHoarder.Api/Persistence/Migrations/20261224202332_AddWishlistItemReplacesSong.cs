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
