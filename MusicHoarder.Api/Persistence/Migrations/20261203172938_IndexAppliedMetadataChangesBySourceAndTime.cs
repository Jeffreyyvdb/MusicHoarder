using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261203172938_IndexAppliedMetadataChangesBySourceAndTime : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_SongMetadataChanges_Source_CreatedAtUtc",
            table: "SongMetadataChanges",
            columns: new[] { "Source", "CreatedAtUtc" },
            filter: "\"AppliedAtUtc\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_SongMetadataChanges_Source_CreatedAtUtc",
            table: "SongMetadataChanges");
    }
}
