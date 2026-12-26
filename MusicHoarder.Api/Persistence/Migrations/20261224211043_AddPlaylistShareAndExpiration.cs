using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261224211043_AddPlaylistShareAndExpiration : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<int>(
            name: "SongId",
            table: "SongShares",
            type: "integer",
            nullable: true,
            oldClrType: typeof(int),
            oldType: "integer");

        migrationBuilder.AddColumn<DateTime>(
            name: "ExpiresAtUtc",
            table: "SongShares",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "PlaylistId",
            table: "SongShares",
            type: "integer",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_SongShares_OwnerUserId_PlaylistId",
            table: "SongShares",
            columns: new[] { "OwnerUserId", "PlaylistId" });

        migrationBuilder.CreateIndex(
            name: "IX_SongShares_PlaylistId",
            table: "SongShares",
            column: "PlaylistId");

        migrationBuilder.AddCheckConstraint(
            name: "CK_SongShares_Target",
            table: "SongShares",
            sql: "(\"Scope\" = 2 AND \"PlaylistId\" IS NOT NULL AND \"SongId\" IS NULL) OR (\"Scope\" IN (0, 1) AND \"SongId\" IS NOT NULL AND \"PlaylistId\" IS NULL)");

        migrationBuilder.AddForeignKey(
            name: "FK_SongShares_Playlists_PlaylistId",
            table: "SongShares",
            column: "PlaylistId",
            principalTable: "Playlists",
            principalColumn: "Id",
            onDelete: ReferentialAction.Cascade);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_SongShares_Playlists_PlaylistId",
            table: "SongShares");

        migrationBuilder.DropIndex(
            name: "IX_SongShares_OwnerUserId_PlaylistId",
            table: "SongShares");

        migrationBuilder.DropIndex(
            name: "IX_SongShares_PlaylistId",
            table: "SongShares");

        migrationBuilder.DropCheckConstraint(
            name: "CK_SongShares_Target",
            table: "SongShares");

        // Playlist shares have no song, and the older schema has no place for them.
        migrationBuilder.Sql("DELETE FROM \"SongShares\" WHERE \"Scope\" = 2;");

        migrationBuilder.DropColumn(
            name: "ExpiresAtUtc",
            table: "SongShares");

        migrationBuilder.DropColumn(
            name: "PlaylistId",
            table: "SongShares");

        migrationBuilder.AlterColumn<int>(
            name: "SongId",
            table: "SongShares",
            type: "integer",
            nullable: false,
            defaultValue: 0,
            oldClrType: typeof(int),
            oldType: "integer",
            oldNullable: true);
    }
}
