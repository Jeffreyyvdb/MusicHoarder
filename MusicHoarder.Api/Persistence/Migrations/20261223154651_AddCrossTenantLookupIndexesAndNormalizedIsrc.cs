using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261223154651_AddCrossTenantLookupIndexesAndNormalizedIsrc : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_WishlistItems_DeezerTrackId",
            table: "WishlistItems");

        migrationBuilder.DropIndex(
            name: "IX_WishlistItems_DownloadedSourceId",
            table: "WishlistItems");

        migrationBuilder.DropIndex(
            name: "IX_WishlistItems_SpotifyTrackId",
            table: "WishlistItems");

        migrationBuilder.DropIndex(
            name: "IX_Songs_SpotifyId",
            table: "Songs");

        migrationBuilder.AddColumn<string>(
            name: "NormalizedIsrc",
            table: "WishlistItems",
            type: "character varying(32)",
            maxLength: 32,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "NormalizedIsrc",
            table: "Songs",
            type: "text",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_WishlistItems_DeezerTrackId",
            table: "WishlistItems",
            column: "DeezerTrackId",
            filter: "\"Status\" = 3 AND \"DownloadedFilePath\" IS NOT NULL AND \"DeezerTrackId\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_WishlistItems_DownloadedSourceId",
            table: "WishlistItems",
            column: "DownloadedSourceId",
            filter: "\"Status\" = 3 AND \"DownloadedFilePath\" IS NOT NULL AND \"DownloadedSourceId\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_WishlistItems_NormalizedIsrc_Downloaded",
            table: "WishlistItems",
            column: "NormalizedIsrc",
            filter: "\"Status\" = 3 AND \"DownloadedFilePath\" IS NOT NULL AND \"NormalizedIsrc\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_WishlistItems_SpotifyTrackId",
            table: "WishlistItems",
            column: "SpotifyTrackId",
            filter: "\"Status\" = 3 AND \"DownloadedFilePath\" IS NOT NULL AND \"SpotifyTrackId\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_NormalizedIsrc_Active",
            table: "Songs",
            column: "NormalizedIsrc",
            filter: "\"NormalizedIsrc\" IS NOT NULL AND \"DeletedAtUtc\" IS NULL AND NOT \"IsSynthetic\"");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_SpotifyId",
            table: "Songs",
            column: "SpotifyId",
            filter: "\"SpotifyId\" IS NOT NULL AND \"DeletedAtUtc\" IS NULL AND NOT \"IsSynthetic\"");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_WishlistItems_DeezerTrackId",
            table: "WishlistItems");

        migrationBuilder.DropIndex(
            name: "IX_WishlistItems_DownloadedSourceId",
            table: "WishlistItems");

        migrationBuilder.DropIndex(
            name: "IX_WishlistItems_NormalizedIsrc_Downloaded",
            table: "WishlistItems");

        migrationBuilder.DropIndex(
            name: "IX_WishlistItems_SpotifyTrackId",
            table: "WishlistItems");

        migrationBuilder.DropIndex(
            name: "IX_Songs_NormalizedIsrc_Active",
            table: "Songs");

        migrationBuilder.DropIndex(
            name: "IX_Songs_SpotifyId",
            table: "Songs");

        migrationBuilder.DropColumn(
            name: "NormalizedIsrc",
            table: "WishlistItems");

        migrationBuilder.DropColumn(
            name: "NormalizedIsrc",
            table: "Songs");

        migrationBuilder.CreateIndex(
            name: "IX_WishlistItems_DeezerTrackId",
            table: "WishlistItems",
            column: "DeezerTrackId",
            filter: "\"DeezerTrackId\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_WishlistItems_DownloadedSourceId",
            table: "WishlistItems",
            column: "DownloadedSourceId",
            filter: "\"DownloadedSourceId\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_WishlistItems_SpotifyTrackId",
            table: "WishlistItems",
            column: "SpotifyTrackId",
            filter: "\"SpotifyTrackId\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_SpotifyId",
            table: "Songs",
            column: "SpotifyId",
            filter: "\"SpotifyId\" IS NOT NULL");
    }
}
