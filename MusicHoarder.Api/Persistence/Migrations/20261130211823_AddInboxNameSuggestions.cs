using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261130211823_AddInboxNameSuggestions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "InboxNameSuggestions",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                Kind = table.Column<int>(type: "integer", nullable: false),
                Position = table.Column<int>(type: "integer", nullable: false),
                Payload = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_InboxNameSuggestions", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "InboxNameSuggestionSets",
            columns: table => new
            {
                OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                InputStamp = table.Column<byte[]>(type: "bytea", nullable: true),
                ComputedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_InboxNameSuggestionSets", x => x.OwnerUserId);
            });

        migrationBuilder.CreateIndex(
            name: "IX_InboxNameSuggestions_OwnerUserId_Kind_Position",
            table: "InboxNameSuggestions",
            columns: new[] { "OwnerUserId", "Kind", "Position" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "InboxNameSuggestions");

        migrationBuilder.DropTable(
            name: "InboxNameSuggestionSets");
    }
}
