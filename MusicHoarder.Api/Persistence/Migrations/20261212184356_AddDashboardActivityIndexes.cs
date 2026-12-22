using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <summary>
/// Builds the six dashboard activity indexes concurrently outside EF's migration transaction, so
/// upgrading a large library does not block writes to Songs.
/// </summary>
public partial class _20261212184356_AddDashboardActivityIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        BuildIndexConcurrently(migrationBuilder, "IX_Songs_Activity_BuildFailed",
            """("OwnerUserId", "LibraryBuildLastAttemptedAtUtc", "IndexedAtUtc") WHERE "DeletedAtUtc" IS NULL AND "LibraryBuildStatus" = 4""");

        BuildIndexConcurrently(migrationBuilder, "IX_Songs_Activity_EnrichmentFailed",
            """("OwnerUserId", "EnrichedAtUtc", "IndexedAtUtc") WHERE "DeletedAtUtc" IS NULL AND "EnrichmentStatus" = 3""");

        BuildIndexConcurrently(migrationBuilder, "IX_Songs_Activity_InLibrary",
            """("OwnerUserId", "AcquiredAtUtc") WHERE "DeletedAtUtc" IS NULL AND "DestinationPath" IS NOT NULL AND "AcquiredAtUtc" IS NOT NULL""");

        BuildIndexConcurrently(migrationBuilder, "IX_Songs_Activity_InLibraryLegacy",
            """("OwnerUserId", "IndexedAtUtc") WHERE "DeletedAtUtc" IS NULL AND "DestinationPath" IS NOT NULL AND "AcquiredAtUtc" IS NULL""");

        BuildIndexConcurrently(migrationBuilder, "IX_Songs_Activity_MatchedUnbuilt",
            """("OwnerUserId", "EnrichedAtUtc") WHERE "DeletedAtUtc" IS NULL AND "EnrichmentStatus" = 1 AND "DestinationPath" IS NULL AND "PreviousDestinationPath" IS NULL AND "EnrichedAtUtc" IS NOT NULL""");

        BuildIndexConcurrently(migrationBuilder, "IX_Songs_Activity_NeedsReview",
            """("OwnerUserId", "EnrichedAtUtc", "IndexedAtUtc") WHERE "DeletedAtUtc" IS NULL AND "EnrichmentStatus" = 2""");
    }

    private static void BuildIndexConcurrently(MigrationBuilder migrationBuilder, string name, string definition)
    {
        // A failed concurrent build can leave an invalid index with this name. Drop it before
        // creating the index again so a retry cannot silently leave the index unusable.
        migrationBuilder.Sql($"""DROP INDEX CONCURRENTLY IF EXISTS "{name}";""", suppressTransaction: true);
        migrationBuilder.Sql($"""CREATE INDEX CONCURRENTLY "{name}" ON "Songs" {definition};""", suppressTransaction: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""DROP INDEX CONCURRENTLY IF EXISTS "IX_Songs_Activity_BuildFailed";""", suppressTransaction: true);

        migrationBuilder.Sql("""DROP INDEX CONCURRENTLY IF EXISTS "IX_Songs_Activity_EnrichmentFailed";""", suppressTransaction: true);

        migrationBuilder.Sql("""DROP INDEX CONCURRENTLY IF EXISTS "IX_Songs_Activity_InLibrary";""", suppressTransaction: true);

        migrationBuilder.Sql("""DROP INDEX CONCURRENTLY IF EXISTS "IX_Songs_Activity_InLibraryLegacy";""", suppressTransaction: true);

        migrationBuilder.Sql("""DROP INDEX CONCURRENTLY IF EXISTS "IX_Songs_Activity_MatchedUnbuilt";""", suppressTransaction: true);

        migrationBuilder.Sql("""DROP INDEX CONCURRENTLY IF EXISTS "IX_Songs_Activity_NeedsReview";""", suppressTransaction: true);
    }
}
