using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261224122934_AddImportedListKey : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ImportKey",
            table: "WishlistSources",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_WishlistSources_OwnerUserId_SourceType_ImportKey",
            table: "WishlistSources",
            columns: new[] { "OwnerUserId", "SourceType", "ImportKey" },
            unique: true,
            filter: "\"ImportKey\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_WishlistSources_OwnerUserId_SourceType_ImportKey",
            table: "WishlistSources");

        migrationBuilder.DropColumn(
            name: "ImportKey",
            table: "WishlistSources");
    }
}
