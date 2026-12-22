using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261222134558_AddSpotifyLoginExpiry : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "AuthorizedAtUtc",
            table: "SpotifySettings",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "ReconnectNeededSinceUtc",
            table: "SpotifySettings",
            type: "timestamp with time zone",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "AuthorizedAtUtc",
            table: "SpotifySettings");

        migrationBuilder.DropColumn(
            name: "ReconnectNeededSinceUtc",
            table: "SpotifySettings");
    }
}
