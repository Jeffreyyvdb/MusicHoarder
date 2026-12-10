using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261210172338_ReorderSongsNormalizedAlbumKeyIndex : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Songs_OwnerUserId_DeletedAtUtc_EnrichmentStatus_NormalizedA~",
            table: "Songs");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_OwnerUserId_DeletedAtUtc_NormalizedAlbumKey_Normalize~",
            table: "Songs",
            columns: new[] { "OwnerUserId", "DeletedAtUtc", "NormalizedAlbumKey", "NormalizedArtistKey", "EnrichmentStatus" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Songs_OwnerUserId_DeletedAtUtc_NormalizedAlbumKey_Normalize~",
            table: "Songs");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_OwnerUserId_DeletedAtUtc_EnrichmentStatus_NormalizedA~",
            table: "Songs",
            columns: new[] { "OwnerUserId", "DeletedAtUtc", "EnrichmentStatus", "NormalizedArtistKey", "NormalizedAlbumKey" });
    }
}
