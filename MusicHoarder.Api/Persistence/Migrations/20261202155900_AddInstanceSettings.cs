using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261202155900_AddInstanceSettings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "LikeLastSyncedTarget",
            table: "Songs",
            type: "text",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "InstanceSettings",
            columns: table => new
            {
                Key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Value = table.Column<string>(type: "text", nullable: true),
                SecretValue = table.Column<string>(type: "text", nullable: true),
                BoundOrigin = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_InstanceSettings", x => x.Key);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "InstanceSettings");

        migrationBuilder.DropColumn(
            name: "LikeLastSyncedTarget",
            table: "Songs");
    }
}
