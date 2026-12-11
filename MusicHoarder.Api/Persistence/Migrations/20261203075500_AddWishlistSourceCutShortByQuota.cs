using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class AddWishlistSourceCutShortByQuota : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // A preview may already have applied this column under the pre-merge migration ID.
        migrationBuilder.Sql("""
            ALTER TABLE "WishlistSources"
                ADD COLUMN IF NOT EXISTS "CutShortByQuota" boolean NOT NULL DEFAULT false;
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
                    WHERE "MigrationId" = '20261202100809_AddWishlistSourceCutShortByQuota'
                ) THEN
                    ALTER TABLE "WishlistSources" DROP COLUMN "CutShortByQuota";
                END IF;
            END $$;
            """);
    }
}
