using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <summary>
/// Indexes for the hosted lookups that search every library at once, built concurrently outside EF's
/// migration transaction so a large library stays writable. The two ISRC indexes are on the expression the
/// lookups compare, which EF's model cannot declare.
/// </summary>
public partial class _20261223112724_AddCrossLibraryLookupIndexes : Migration
{
    private const string NormalizedIsrc =
        """(replace(upper(btrim("Isrc", E' \t\n\r')), '-', '')) WHERE "Isrc" IS NOT NULL""";

    private static readonly (string Table, string Name, string Definition)[] Indexes =
    [
        ("Songs", "IX_Songs_SourcePath", """("SourcePath")"""),
        ("Songs", "IX_Songs_PreviousDestinationPath", """("PreviousDestinationPath") WHERE "PreviousDestinationPath" IS NOT NULL"""),
        ("Songs", "IX_Songs_SpotifyId", """("SpotifyId") WHERE "SpotifyId" IS NOT NULL"""),
        ("Songs", "IX_Songs_NormalizedIsrc", NormalizedIsrc),
        ("WishlistItems", "IX_WishlistItems_SpotifyTrackId", """("SpotifyTrackId") WHERE "SpotifyTrackId" IS NOT NULL"""),
        ("WishlistItems", "IX_WishlistItems_DeezerTrackId", """("DeezerTrackId") WHERE "DeezerTrackId" IS NOT NULL"""),
        ("WishlistItems", "IX_WishlistItems_DownloadedSourceId", """("DownloadedSourceId") WHERE "DownloadedSourceId" IS NOT NULL"""),
        ("WishlistItems", "IX_WishlistItems_NormalizedIsrc", NormalizedIsrc),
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
