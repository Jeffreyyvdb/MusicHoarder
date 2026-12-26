using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261226203804_AddLibraryPathTemplate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "LibraryPathTemplate",
            table: "Songs",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "LibraryPathTemplate",
            table: "RuntimeSettings",
            type: "text",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "LibraryPathTemplate",
            table: "Songs");

        migrationBuilder.DropColumn(
            name: "LibraryPathTemplate",
            table: "RuntimeSettings");
    }
}
