using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261226102107_OneLikedSongsRowPerAccount : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Two overlapping requests could each add a Liked Songs row. Everything moves to the oldest one.
        migrationBuilder.Sql(
            """
            CREATE TEMP TABLE liked_duplicates ON COMMIT DROP AS
            SELECT "Id", "KeptId" FROM (
                SELECT "Id", MIN("Id") OVER (PARTITION BY "OwnerUserId") AS "KeptId"
                FROM "WishlistSources" WHERE "SourceType" = 0
            ) liked WHERE "Id" <> "KeptId";

            UPDATE "WishlistSources" kept
            SET "AutoSync" = kept."AutoSync" OR gone."AutoSync",
                "CutShortByQuota" = kept."CutShortByQuota" OR gone."CutShortByQuota"
            FROM (
                SELECT d."KeptId", bool_or(s."AutoSync") AS "AutoSync", bool_or(s."CutShortByQuota") AS "CutShortByQuota"
                FROM liked_duplicates d JOIN "WishlistSources" s ON s."Id" = d."Id"
                GROUP BY d."KeptId"
            ) gone
            WHERE kept."Id" = gone."KeptId";

            UPDATE "WishlistItems" i SET "WishlistSourceId" = d."KeptId"
            FROM liked_duplicates d WHERE i."WishlistSourceId" = d."Id";

            -- A source has one playlist. The kept source takes a duplicate's when it has none itself. Of the
            -- others, one with songs added by hand stays as an ordinary playlist (the delete below clears its
            -- source) and an empty one goes.
            UPDATE "Playlists" p SET "WishlistSourceId" = moved."KeptId"
            FROM (
                SELECT d."KeptId", MIN(own."Id") AS "PlaylistId"
                FROM liked_duplicates d JOIN "Playlists" own ON own."WishlistSourceId" = d."Id"
                WHERE NOT EXISTS (SELECT 1 FROM "Playlists" k WHERE k."WishlistSourceId" = d."KeptId")
                GROUP BY d."KeptId"
            ) moved
            WHERE p."Id" = moved."PlaylistId";

            DELETE FROM "Playlists" p USING liked_duplicates d
            WHERE p."WishlistSourceId" = d."Id"
              AND NOT EXISTS (SELECT 1 FROM "PlaylistEntries" e WHERE e."PlaylistId" = p."Id");

            DELETE FROM "WishlistSources" s USING liked_duplicates d WHERE s."Id" = d."Id";

            DELETE FROM "ExportedPlaylists" e USING "ExportedPlaylists" older
            WHERE e."Kind" = 0 AND older."Kind" = 0
              AND older."OwnerUserId" = e."OwnerUserId" AND older."Id" < e."Id";
            """);

        migrationBuilder.CreateIndex(
            name: "IX_WishlistSources_OwnerUserId_LikedSongs",
            table: "WishlistSources",
            column: "OwnerUserId",
            unique: true,
            filter: "\"SourceType\" = 0");

        migrationBuilder.CreateIndex(
            name: "IX_ExportedPlaylists_OwnerUserId_LikedSongs",
            table: "ExportedPlaylists",
            column: "OwnerUserId",
            unique: true,
            filter: "\"Kind\" = 0");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_WishlistSources_OwnerUserId_LikedSongs",
            table: "WishlistSources");

        migrationBuilder.DropIndex(
            name: "IX_ExportedPlaylists_OwnerUserId_LikedSongs",
            table: "ExportedPlaylists");
    }
}
