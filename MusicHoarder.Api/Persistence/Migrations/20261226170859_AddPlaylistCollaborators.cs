using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261226170859_AddPlaylistCollaborators : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "AddedByUserId",
            table: "PlaylistEntries",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "PlaylistCollaborators",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                PlaylistId = table.Column<int>(type: "integer", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                Role = table.Column<int>(type: "integer", nullable: false),
                InvitedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                AddedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PlaylistCollaborators", x => x.Id);
                table.ForeignKey(
                    name: "FK_PlaylistCollaborators_Playlists_PlaylistId",
                    column: x => x.PlaylistId,
                    principalTable: "Playlists",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_PlaylistCollaborators_PlaylistId_UserId",
            table: "PlaylistCollaborators",
            columns: new[] { "PlaylistId", "UserId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_PlaylistCollaborators_UserId",
            table: "PlaylistCollaborators",
            column: "UserId");

        migrationBuilder.Sql(
            """
            CREATE OR REPLACE FUNCTION "DeletedAccountGuard_InvitedByUserId_UserId"() RETURNS trigger LANGUAGE plpgsql
              SET search_path FROM CURRENT AS $guard$
            DECLARE
              gone boolean;
            BEGIN
              SELECT bool_or(account."DeletedAtUtc" IS NOT NULL) INTO gone FROM (
                SELECT "DeletedAtUtc" FROM "Users"
                WHERE "Id" IN (NEW."InvitedByUserId", NEW."UserId")
                ORDER BY "Id" FOR KEY SHARE) account;
              IF gone THEN
                RETURN NULL;
              END IF;
              RETURN NEW;
            END
            $guard$;
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "PlaylistCollaborators";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "PlaylistCollaborators"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_InvitedByUserId_UserId"();

            CREATE OR REPLACE FUNCTION "DeletedAccountGuard_AddedByUserId"() RETURNS trigger LANGUAGE plpgsql
              SET search_path FROM CURRENT AS $guard$
            DECLARE
              gone boolean;
            BEGIN
              SELECT bool_or(account."DeletedAtUtc" IS NOT NULL) INTO gone FROM (
                SELECT "DeletedAtUtc" FROM "Users"
                WHERE "Id" IN (NEW."AddedByUserId")
                ORDER BY "Id" FOR KEY SHARE) account;
              IF gone THEN
                RETURN NULL;
              END IF;
              RETURN NEW;
            END
            $guard$;
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "PlaylistEntries";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "PlaylistEntries"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_AddedByUserId"();
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "PlaylistCollaborators";
            DROP FUNCTION IF EXISTS "DeletedAccountGuard_InvitedByUserId_UserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "PlaylistEntries";
            DROP FUNCTION IF EXISTS "DeletedAccountGuard_AddedByUserId"();
            """);

        migrationBuilder.DropTable(
            name: "PlaylistCollaborators");

        migrationBuilder.DropColumn(
            name: "AddedByUserId",
            table: "PlaylistEntries");
    }
}
