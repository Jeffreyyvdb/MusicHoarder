using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261222175453_AddUserPasswordHash : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // A preview may already have applied this column under a pre-merge migration ID.
        migrationBuilder.Sql("""
            ALTER TABLE "Users"
                ADD COLUMN IF NOT EXISTS "PasswordHash" character varying(512);
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DO $$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1 FROM "__EFMigrationsHistory"
                    WHERE "MigrationId" IN (
                        '20261222140807_AddUserPasswordHash',
                        '20261222143752_AddUserPasswordHash'
                    )
                ) THEN
                    ALTER TABLE "Users" DROP COLUMN IF EXISTS "PasswordHash";
                END IF;
            END $$;
            """);
    }
}
