using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261222160000_AddWishlistProviderAttemptsAndPreferredProvider : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "PreferredDownloadProvider",
            table: "WishlistItems",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ProviderAttemptsJson",
            table: "WishlistItems",
            type: "character varying(4096)",
            maxLength: 4096,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "PreferredDownloadProvider",
            table: "WishlistItems");

        migrationBuilder.DropColumn(
            name: "ProviderAttemptsJson",
            table: "WishlistItems");
    }
}
