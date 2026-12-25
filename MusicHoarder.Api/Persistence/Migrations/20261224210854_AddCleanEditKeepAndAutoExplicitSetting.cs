using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261224210854_AddCleanEditKeepAndAutoExplicitSetting : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "AutomaticExplicitUpgradesEnabled",
            table: "RuntimeSettings",
            type: "boolean",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "KeptAtUtc",
            table: "CleanEditChecks",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "KeptClean",
            table: "CleanEditChecks",
            type: "boolean",
            nullable: false,
            defaultValue: false);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "AutomaticExplicitUpgradesEnabled",
            table: "RuntimeSettings");

        migrationBuilder.DropColumn(
            name: "KeptAtUtc",
            table: "CleanEditChecks");

        migrationBuilder.DropColumn(
            name: "KeptClean",
            table: "CleanEditChecks");
    }
}
