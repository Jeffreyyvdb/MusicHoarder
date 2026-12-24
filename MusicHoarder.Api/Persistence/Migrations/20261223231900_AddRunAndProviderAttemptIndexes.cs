using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <summary>
/// Indexes for the History run list and the provider-retry figures, built concurrently outside EF's
/// migration transaction so a running scan or enrichment pass can keep writing.
/// </summary>
public partial class _20261223231900_AddRunAndProviderAttemptIndexes : Migration
{
    private static readonly (string Table, string Name, string Definition)[] Indexes =
    [
        ("SongProviderAttempts", "IX_SongProviderAttempts_AttemptedAtUtc_SongId", """("AttemptedAtUtc", "SongId")"""),
        ("SongProviderAttempts", "IX_SongProviderAttempts_NextRetryAfterUtc",
            """("NextRetryAfterUtc") WHERE "Status" IN (2, 4) AND "NextRetryAfterUtc" IS NOT NULL"""),
        ("IngestRuns", "IX_IngestRuns_ReportsAChange",
            """("OwnerUserId", "StartedAtUtc") WHERE "Status" IN (0, 2, 3) OR "NewTracks" > 0 OR "NewReview" > 0 OR "NewFailed" > 0"""),
    ];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        foreach (var (table, name, definition) in Indexes)
        {
            // A failed concurrent build leaves an invalid index with this name; a retry must replace it.
            migrationBuilder.Sql($"""DROP INDEX CONCURRENTLY IF EXISTS "{name}";""", suppressTransaction: true);
            migrationBuilder.Sql($"""CREATE INDEX CONCURRENTLY "{name}" ON "{table}" {definition};""", suppressTransaction: true);
        }
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        foreach (var (_, name, _) in Indexes)
            migrationBuilder.Sql($"""DROP INDEX CONCURRENTLY IF EXISTS "{name}";""", suppressTransaction: true);
    }
}
