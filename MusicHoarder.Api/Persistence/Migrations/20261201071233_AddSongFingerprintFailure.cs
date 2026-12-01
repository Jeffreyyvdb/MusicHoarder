using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201071233_AddSongFingerprintFailure : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "FingerprintError",
            table: "Songs",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "FingerprintFailedFileSizeBytes",
            table: "Songs",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "FingerprintFailedLastModifiedUtc",
            table: "Songs",
            type: "timestamp with time zone",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "FingerprintError",
            table: "Songs");

        migrationBuilder.DropColumn(
            name: "FingerprintFailedFileSizeBytes",
            table: "Songs");

        migrationBuilder.DropColumn(
            name: "FingerprintFailedLastModifiedUtc",
            table: "Songs");
    }
}
