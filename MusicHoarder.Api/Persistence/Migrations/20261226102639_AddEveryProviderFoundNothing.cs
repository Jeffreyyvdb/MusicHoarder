using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261226102639_AddEveryProviderFoundNothing : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "EveryProviderFoundNothing",
            table: "Songs",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        // NeedsReview (status 2) without a candidate, and every stored answer is a plain NoMatch (2).
        migrationBuilder.Sql("""
            UPDATE "Songs" s SET "EveryProviderFoundNothing" = TRUE
            WHERE s."EnrichmentStatus" = 2 AND s."MatchedBy" IS NULL
              AND EXISTS (SELECT 1 FROM "SongProviderAttempts" a WHERE a."SongId" = s."Id")
              AND NOT EXISTS (SELECT 1 FROM "SongProviderAttempts" a
                               WHERE a."SongId" = s."Id" AND (a."Status" <> 2 OR a."MatchedDataJson" IS NOT NULL));
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "EveryProviderFoundNothing",
            table: "Songs");
    }
}
