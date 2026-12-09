using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261209213333_AddSongNormalizedAlbumKeys : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "NormalizedAlbumKey",
            table: "Songs",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "NormalizedArtistKey",
            table: "Songs",
            type: "text",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_Songs_OwnerUserId_DeletedAtUtc_EnrichmentStatus_NormalizedA~",
            table: "Songs",
            columns: new[] { "OwnerUserId", "DeletedAtUtc", "EnrichmentStatus", "NormalizedArtistKey", "NormalizedAlbumKey" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Songs_OwnerUserId_DeletedAtUtc_EnrichmentStatus_NormalizedA~",
            table: "Songs");

        migrationBuilder.DropColumn(
            name: "NormalizedAlbumKey",
            table: "Songs");

        migrationBuilder.DropColumn(
            name: "NormalizedArtistKey",
            table: "Songs");
    }
}
