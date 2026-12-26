using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261226100124_AddIdleSweepPartialIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_Songs_PendingBuild",
            table: "Songs",
            column: "Id",
            filter: "\"DeletedAtUtc\" IS NULL AND NOT \"IsSynthetic\" AND NOT \"IsDuplicate\" AND (\"LibraryBuildStatus\" <> 3 OR \"PreviousDestinationPath\" IS NOT NULL OR (\"DestinationPath\" IS NULL AND \"AudioAssetId\" IS NULL))");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_PendingFingerprint",
            table: "Songs",
            column: "Id",
            filter: "\"DeletedAtUtc\" IS NULL AND NOT \"IsSynthetic\" AND NOT \"HasFingerprint\"");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Songs_PendingBuild",
            table: "Songs");

        migrationBuilder.DropIndex(
            name: "IX_Songs_PendingFingerprint",
            table: "Songs");
    }
}
