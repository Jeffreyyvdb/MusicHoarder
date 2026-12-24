using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261224121529_AddSongMusicVideoPurge : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "FileSizeBytes",
            table: "SongMusicVideos",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "PurgedAtUtc",
            table: "SongMusicVideos",
            type: "timestamp with time zone",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "FileSizeBytes",
            table: "SongMusicVideos");

        migrationBuilder.DropColumn(
            name: "PurgedAtUtc",
            table: "SongMusicVideos");
    }
}
