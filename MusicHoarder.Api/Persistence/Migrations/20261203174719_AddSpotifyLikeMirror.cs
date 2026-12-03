using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261203174719_AddSpotifyLikeMirror : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "GrantedScopes",
            table: "SpotifySettings",
            type: "text",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "SpotifyLikeMirrors",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                SongId = table.Column<int>(type: "integer", nullable: false),
                SpotifyAccountId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                SpotifyTrackId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                LastSyncedLiked = table.Column<bool>(type: "boolean", nullable: true),
                PendingLiked = table.Column<bool>(type: "boolean", nullable: true),
                ResolveAttemptedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SpotifyLikeMirrors", x => x.Id);
                table.ForeignKey(
                    name: "FK_SpotifyLikeMirrors_Songs_SongId",
                    column: x => x.SongId,
                    principalTable: "Songs",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_SpotifyLikeMirrors_OwnerUserId_SongId",
            table: "SpotifyLikeMirrors",
            columns: new[] { "OwnerUserId", "SongId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_SpotifyLikeMirrors_SongId",
            table: "SpotifyLikeMirrors",
            column: "SongId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "SpotifyLikeMirrors");

        migrationBuilder.DropColumn(
            name: "GrantedScopes",
            table: "SpotifySettings");
    }
}
