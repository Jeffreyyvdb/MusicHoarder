using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261226170221_AddUnusedFilesPurgeConfirmationAndIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "PurgeConfirmedAtUtc",
            table: "AudioAssets",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_WishlistItems_DownloadedVideoFilePath",
            table: "WishlistItems",
            column: "DownloadedVideoFilePath",
            filter: "\"DownloadedVideoFilePath\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_SongMusicVideos_FilePath",
            table: "SongMusicVideos",
            column: "FilePath",
            filter: "\"FilePath\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_AudioAssets_PurgedAtUtc",
            table: "AudioAssets",
            column: "PurgedAtUtc",
            filter: "\"PurgedAtUtc\" IS NOT NULL AND \"PurgeConfirmedAtUtc\" IS NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_WishlistItems_DownloadedVideoFilePath",
            table: "WishlistItems");

        migrationBuilder.DropIndex(
            name: "IX_SongMusicVideos_FilePath",
            table: "SongMusicVideos");

        migrationBuilder.DropIndex(
            name: "IX_AudioAssets_PurgedAtUtc",
            table: "AudioAssets");

        migrationBuilder.DropColumn(
            name: "PurgeConfirmedAtUtc",
            table: "AudioAssets");
    }
}
