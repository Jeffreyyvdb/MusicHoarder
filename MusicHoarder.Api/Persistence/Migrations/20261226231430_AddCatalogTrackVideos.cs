using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261226231430_AddCatalogTrackVideos : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "CatalogTrackVideos",
            columns: table => new
            {
                DeezerTrackId = table.Column<string>(type: "character varying(19)", maxLength: 19, nullable: false),
                YouTubeVideoId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                VideoTitle = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                DurationMs = table.Column<int>(type: "integer", nullable: true),
                ChosenAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CatalogTrackVideos", x => x.DeezerTrackId);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "CatalogTrackVideos");
    }
}
