using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261210182229_AddSongNormalizedArtistCredits : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string[]>(
            name: "NormalizedArtistCredits",
            table: "Songs",
            type: "text[]",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_Songs_NormalizedArtistCredits",
            table: "Songs",
            column: "NormalizedArtistCredits")
            .Annotation("Npgsql:IndexMethod", "gin");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_OwnerUserId_DeletedAtUtc_NormalizedArtistKey",
            table: "Songs",
            columns: new[] { "OwnerUserId", "DeletedAtUtc", "NormalizedArtistKey" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Songs_NormalizedArtistCredits",
            table: "Songs");

        migrationBuilder.DropIndex(
            name: "IX_Songs_OwnerUserId_DeletedAtUtc_NormalizedArtistKey",
            table: "Songs");

        migrationBuilder.DropColumn(
            name: "NormalizedArtistCredits",
            table: "Songs");
    }
}
