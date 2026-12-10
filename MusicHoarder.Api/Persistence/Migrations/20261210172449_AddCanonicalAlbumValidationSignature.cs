using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261210172449_AddCanonicalAlbumValidationSignature : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ValidationSignature",
            table: "CanonicalAlbums",
            type: "text",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_CanonicalAlbums_Status_ValidationSignature",
            table: "CanonicalAlbums",
            columns: new[] { "Status", "ValidationSignature" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_CanonicalAlbums_Status_ValidationSignature",
            table: "CanonicalAlbums");

        migrationBuilder.DropColumn(
            name: "ValidationSignature",
            table: "CanonicalAlbums");
    }
}
