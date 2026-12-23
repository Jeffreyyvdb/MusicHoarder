using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261223133112_AddSongM3uMatchKeys : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "NormalizedDestinationFileName",
            table: "Songs",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "NormalizedFileName",
            table: "Songs",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "NormalizedTitleKey",
            table: "Songs",
            type: "text",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_Songs_OwnerUserId_DeletedAtUtc_NormalizedDestinationFileName",
            table: "Songs",
            columns: new[] { "OwnerUserId", "DeletedAtUtc", "NormalizedDestinationFileName" },
            filter: "\"NormalizedDestinationFileName\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_OwnerUserId_DeletedAtUtc_NormalizedFileName",
            table: "Songs",
            columns: new[] { "OwnerUserId", "DeletedAtUtc", "NormalizedFileName" });

        migrationBuilder.CreateIndex(
            name: "IX_Songs_OwnerUserId_DeletedAtUtc_NormalizedTitleKey",
            table: "Songs",
            columns: new[] { "OwnerUserId", "DeletedAtUtc", "NormalizedTitleKey" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Songs_OwnerUserId_DeletedAtUtc_NormalizedDestinationFileName",
            table: "Songs");

        migrationBuilder.DropIndex(
            name: "IX_Songs_OwnerUserId_DeletedAtUtc_NormalizedFileName",
            table: "Songs");

        migrationBuilder.DropIndex(
            name: "IX_Songs_OwnerUserId_DeletedAtUtc_NormalizedTitleKey",
            table: "Songs");

        migrationBuilder.DropColumn(
            name: "NormalizedDestinationFileName",
            table: "Songs");

        migrationBuilder.DropColumn(
            name: "NormalizedFileName",
            table: "Songs");

        migrationBuilder.DropColumn(
            name: "NormalizedTitleKey",
            table: "Songs");
    }
}
