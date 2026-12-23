using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261223141953_AddSharedUpgradeFollowups : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "DownloadedFromPickedProvider",
            table: "WishlistItems",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<List<string>>(
            name: "OwnerLeftPaths",
            table: "AudioAssets",
            type: "text[]",
            nullable: true);

        // These were measured with an older rule. The next sweep measures the pairs it needs again.
        migrationBuilder.Sql("""DELETE FROM "AudioAssetComparisons" WHERE "WorstMoment" IS NOT NULL;""");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "DownloadedFromPickedProvider",
            table: "WishlistItems");

        migrationBuilder.DropColumn(
            name: "OwnerLeftPaths",
            table: "AudioAssets");
    }
}
