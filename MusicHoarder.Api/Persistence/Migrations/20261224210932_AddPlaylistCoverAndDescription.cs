using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261224210932_AddPlaylistCoverAndDescription : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "CoverContentType",
            table: "Playlists",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "CoverImagePath",
            table: "Playlists",
            type: "character varying(2048)",
            maxLength: 2048,
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "CoverUpdatedAtUtc",
            table: "Playlists",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Description",
            table: "Playlists",
            type: "character varying(500)",
            maxLength: 500,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "CoverContentType",
            table: "Playlists");

        migrationBuilder.DropColumn(
            name: "CoverImagePath",
            table: "Playlists");

        migrationBuilder.DropColumn(
            name: "CoverUpdatedAtUtc",
            table: "Playlists");

        migrationBuilder.DropColumn(
            name: "Description",
            table: "Playlists");
    }
}
