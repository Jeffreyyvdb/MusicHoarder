using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261227170659_AddArrivalWishes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "LikeOnArrivalAtUtc",
            table: "WishlistItems",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "WishlistItemPlaylists",
            columns: table => new
            {
                WishlistItemId = table.Column<int>(type: "integer", nullable: false),
                PlaylistId = table.Column<int>(type: "integer", nullable: false),
                AddedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WishlistItemPlaylists", x => new { x.WishlistItemId, x.PlaylistId });
                table.ForeignKey(
                    name: "FK_WishlistItemPlaylists_Playlists_PlaylistId",
                    column: x => x.PlaylistId,
                    principalTable: "Playlists",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_WishlistItemPlaylists_WishlistItems_WishlistItemId",
                    column: x => x.WishlistItemId,
                    principalTable: "WishlistItems",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_WishlistItemPlaylists_PlaylistId",
            table: "WishlistItemPlaylists",
            column: "PlaylistId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "WishlistItemPlaylists");

        migrationBuilder.DropColumn(
            name: "LikeOnArrivalAtUtc",
            table: "WishlistItems");
    }
}
