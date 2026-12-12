using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261212184356_AddDashboardActivityIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_Songs_Activity_BuildFailed",
            table: "Songs",
            columns: new[] { "OwnerUserId", "LibraryBuildLastAttemptedAtUtc", "IndexedAtUtc" },
            filter: "\"DeletedAtUtc\" IS NULL AND \"LibraryBuildStatus\" = 4");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_Activity_EnrichmentFailed",
            table: "Songs",
            columns: new[] { "OwnerUserId", "EnrichedAtUtc", "IndexedAtUtc" },
            filter: "\"DeletedAtUtc\" IS NULL AND \"EnrichmentStatus\" = 3");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_Activity_InLibrary",
            table: "Songs",
            columns: new[] { "OwnerUserId", "AcquiredAtUtc" },
            filter: "\"DeletedAtUtc\" IS NULL AND \"DestinationPath\" IS NOT NULL AND \"AcquiredAtUtc\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_Activity_InLibraryLegacy",
            table: "Songs",
            columns: new[] { "OwnerUserId", "IndexedAtUtc" },
            filter: "\"DeletedAtUtc\" IS NULL AND \"DestinationPath\" IS NOT NULL AND \"AcquiredAtUtc\" IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_Activity_MatchedUnbuilt",
            table: "Songs",
            columns: new[] { "OwnerUserId", "EnrichedAtUtc" },
            filter: "\"DeletedAtUtc\" IS NULL AND \"EnrichmentStatus\" = 1 AND \"DestinationPath\" IS NULL AND \"PreviousDestinationPath\" IS NULL AND \"EnrichedAtUtc\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_Activity_NeedsReview",
            table: "Songs",
            columns: new[] { "OwnerUserId", "EnrichedAtUtc", "IndexedAtUtc" },
            filter: "\"DeletedAtUtc\" IS NULL AND \"EnrichmentStatus\" = 2");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Songs_Activity_BuildFailed",
            table: "Songs");

        migrationBuilder.DropIndex(
            name: "IX_Songs_Activity_EnrichmentFailed",
            table: "Songs");

        migrationBuilder.DropIndex(
            name: "IX_Songs_Activity_InLibrary",
            table: "Songs");

        migrationBuilder.DropIndex(
            name: "IX_Songs_Activity_InLibraryLegacy",
            table: "Songs");

        migrationBuilder.DropIndex(
            name: "IX_Songs_Activity_MatchedUnbuilt",
            table: "Songs");

        migrationBuilder.DropIndex(
            name: "IX_Songs_Activity_NeedsReview",
            table: "Songs");
    }
}
