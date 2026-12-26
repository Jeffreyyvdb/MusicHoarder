using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261226170143_AddDataExportIndexes : Migration
{
    private static readonly (string Table, string Name, string Definition)[] Indexes =
    [
        (
            "WishlistItems",
            "IX_WishlistItems_Owner_Source_SpotifyAddedAt_Id",
            """("OwnerUserId", "WishlistSourceId", "SpotifyAddedAtUtc", "Id") WHERE "WishlistSourceId" IS NOT NULL"""
        ),
        (
            "ChatMessages",
            "IX_ChatMessages_SenderUserId_Id",
            """("SenderUserId", "Id")"""
        ),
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
