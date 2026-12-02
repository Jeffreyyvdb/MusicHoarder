using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201171351_AddSongSkips : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "SongSkips",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                ClientId = table.Column<Guid>(type: "uuid", nullable: false),
                SongId = table.Column<int>(type: "integer", nullable: false),
                SkippedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                PositionSeconds = table.Column<double>(type: "double precision", nullable: true),
                Source = table.Column<int>(type: "integer", nullable: false),
                Title = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                Artist = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                AlbumArtist = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                Album = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                Genre = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                DurationSeconds = table.Column<int>(type: "integer", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SongSkips", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_SongSkips_UserId_ClientId",
            table: "SongSkips",
            columns: new[] { "UserId", "ClientId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_SongSkips_UserId_SkippedAtUtc",
            table: "SongSkips",
            columns: new[] { "UserId", "SkippedAtUtc" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "SongSkips");
    }
}
