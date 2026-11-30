using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261130172813_AddInboxNameCounts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "InboxNameCounts",
            columns: table => new
            {
                OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                Artists = table.Column<int>(type: "integer", nullable: false),
                Albums = table.Column<int>(type: "integer", nullable: false),
                InputStamp = table.Column<byte[]>(type: "bytea", nullable: true),
                ComputedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_InboxNameCounts", x => x.OwnerUserId);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "InboxNameCounts");
    }
}
