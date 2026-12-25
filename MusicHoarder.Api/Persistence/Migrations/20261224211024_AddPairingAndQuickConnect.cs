using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261224211024_AddPairingAndQuickConnect : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "PairingTokens",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                TokenHash = table.Column<byte[]>(type: "bytea", nullable: false),
                Origin = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                IssuedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ConsumedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                RequestedFromIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                RequestedUserAgent = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PairingTokens", x => x.Id);
                table.ForeignKey(
                    name: "FK_PairingTokens_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "QuickConnectRequests",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                CodeHash = table.Column<byte[]>(type: "bytea", nullable: false),
                SecretHash = table.Column<byte[]>(type: "bytea", nullable: false),
                Status = table.Column<int>(type: "integer", nullable: false),
                ApprovedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                IssuedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ApprovedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                ConsumedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                RequestedFromIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                RequestedUserAgent = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_QuickConnectRequests", x => x.Id);
                table.ForeignKey(
                    name: "FK_QuickConnectRequests_Users_ApprovedByUserId",
                    column: x => x.ApprovedByUserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_PairingTokens_TokenHash",
            table: "PairingTokens",
            column: "TokenHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_PairingTokens_UserId_ConsumedAtUtc_ExpiresAtUtc",
            table: "PairingTokens",
            columns: new[] { "UserId", "ConsumedAtUtc", "ExpiresAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_QuickConnectRequests_ApprovedByUserId",
            table: "QuickConnectRequests",
            column: "ApprovedByUserId");

        migrationBuilder.CreateIndex(
            name: "IX_QuickConnectRequests_CodeHash",
            table: "QuickConnectRequests",
            column: "CodeHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_QuickConnectRequests_SecretHash",
            table: "QuickConnectRequests",
            column: "SecretHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_QuickConnectRequests_Status_ExpiresAtUtc",
            table: "QuickConnectRequests",
            columns: new[] { "Status", "ExpiresAtUtc" });

        migrationBuilder.Sql(
            """
            CREATE OR REPLACE FUNCTION "DeletedAccountGuard_ApprovedByUserId"() RETURNS trigger LANGUAGE plpgsql
              SET search_path FROM CURRENT AS $guard$
            DECLARE
              gone boolean;
            BEGIN
              SELECT bool_or(account."DeletedAtUtc" IS NOT NULL) INTO gone FROM (
                SELECT "DeletedAtUtc" FROM "Users"
                WHERE "Id" IN (NEW."ApprovedByUserId")
                ORDER BY "Id" FOR KEY SHARE) account;
              IF gone THEN
                RETURN NULL;
              END IF;
              RETURN NEW;
            END
            $guard$;
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "PairingTokens";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "PairingTokens"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_UserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "QuickConnectRequests";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "QuickConnectRequests"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_ApprovedByUserId"();
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "PairingTokens";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "QuickConnectRequests";
            DROP FUNCTION IF EXISTS "DeletedAccountGuard_ApprovedByUserId"();
            """);

        migrationBuilder.DropTable(
            name: "PairingTokens");

        migrationBuilder.DropTable(
            name: "QuickConnectRequests");
    }
}
