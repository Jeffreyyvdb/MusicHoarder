using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261226171415_AddSongRatings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "Rating",
            table: "UserSongStates",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "Rating",
            table: "Songs",
            type: "integer",
            nullable: true);

        migrationBuilder.AddCheckConstraint(
            name: "CK_UserSongStates_Rating_Range",
            table: "UserSongStates",
            sql: "\"Rating\" IS NULL OR (\"Rating\" >= 1 AND \"Rating\" <= 5)");

        migrationBuilder.AddCheckConstraint(
            name: "CK_Songs_Rating_Range",
            table: "Songs",
            sql: "\"Rating\" IS NULL OR (\"Rating\" >= 1 AND \"Rating\" <= 5)");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "CK_UserSongStates_Rating_Range",
            table: "UserSongStates");

        migrationBuilder.DropCheckConstraint(
            name: "CK_Songs_Rating_Range",
            table: "Songs");

        migrationBuilder.DropColumn(
            name: "Rating",
            table: "UserSongStates");

        migrationBuilder.DropColumn(
            name: "Rating",
            table: "Songs");
    }
}
