using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261223120431_AddSharedUpgradeRecords : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<List<string>>(
            name: "LeftPaths",
            table: "AudioAssets",
            type: "text[]",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "AudioAssetComparisons",
            columns: table => new
            {
                LowAssetId = table.Column<int>(type: "integer", nullable: false),
                HighAssetId = table.Column<int>(type: "integer", nullable: false),
                Similarity = table.Column<double>(type: "double precision", nullable: false),
                WorstStretch = table.Column<double>(type: "double precision", nullable: false),
                ExtraFrames = table.Column<int>(type: "integer", nullable: false),
                WorstMoment = table.Column<double>(type: "double precision", nullable: true),
                ComparedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AudioAssetComparisons", x => new { x.LowAssetId, x.HighAssetId });
                table.ForeignKey(
                    name: "FK_AudioAssetComparisons_AudioAssets_HighAssetId",
                    column: x => x.HighAssetId,
                    principalTable: "AudioAssets",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_AudioAssetComparisons_AudioAssets_LowAssetId",
                    column: x => x.LowAssetId,
                    principalTable: "AudioAssets",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_AudioAssetComparisons_HighAssetId",
            table: "AudioAssetComparisons",
            column: "HighAssetId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AudioAssetComparisons");

        migrationBuilder.DropColumn(
            name: "LeftPaths",
            table: "AudioAssets");
    }
}
