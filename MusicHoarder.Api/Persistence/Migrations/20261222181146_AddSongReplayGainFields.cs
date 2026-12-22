using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261222181146_AddSongReplayGainFields : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<double>(
            name: "ReplayGainAlbumGain",
            table: "Songs",
            type: "double precision",
            nullable: true);

        migrationBuilder.AddColumn<double>(
            name: "ReplayGainAlbumPeak",
            table: "Songs",
            type: "double precision",
            nullable: true);

        migrationBuilder.AddColumn<double>(
            name: "ReplayGainTrackGain",
            table: "Songs",
            type: "double precision",
            nullable: true);

        migrationBuilder.AddColumn<double>(
            name: "ReplayGainTrackPeak",
            table: "Songs",
            type: "double precision",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ReplayGainAlbumGain",
            table: "Songs");

        migrationBuilder.DropColumn(
            name: "ReplayGainAlbumPeak",
            table: "Songs");

        migrationBuilder.DropColumn(
            name: "ReplayGainTrackGain",
            table: "Songs");

        migrationBuilder.DropColumn(
            name: "ReplayGainTrackPeak",
            table: "Songs");
    }
}
