using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261226170944_AddSubsonicAppTokens : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "SubsonicAppTokens",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                Token = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                TokenPrefix = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                LastUsedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SubsonicAppTokens", x => x.Id);
                table.ForeignKey(
                    name: "FK_SubsonicAppTokens_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_SubsonicAppTokens_TokenHash",
            table: "SubsonicAppTokens",
            column: "TokenHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_SubsonicAppTokens_UserId",
            table: "SubsonicAppTokens",
            column: "UserId",
            unique: true);

        migrationBuilder.Sql("""
            CREATE OR REPLACE FUNCTION "DeletedAccountGuard_UserId"() RETURNS trigger LANGUAGE plpgsql
              SET search_path FROM CURRENT AS $guard$
            DECLARE
              gone boolean;
            BEGIN
              SELECT bool_or(account."DeletedAtUtc" IS NOT NULL) INTO gone FROM (
                SELECT "DeletedAtUtc" FROM "Users"
                WHERE "Id" IN (NEW."UserId")
                ORDER BY "Id" FOR KEY SHARE) account;
              IF gone THEN
                RETURN NULL;
              END IF;
              RETURN NEW;
            END
            $guard$;
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "SubsonicAppTokens";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "SubsonicAppTokens"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_UserId"();
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "SubsonicAppTokens");
    }
}
