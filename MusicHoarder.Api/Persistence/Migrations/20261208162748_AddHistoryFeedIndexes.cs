using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <summary>
/// Builds the 19 history-feed indexes concurrently outside EF's migration transaction so
/// upgrading large libraries allows writes to Songs and the history tables.
/// </summary>
public partial class _20261208162748_AddHistoryFeedIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        BuildIndexConcurrently(migrationBuilder, "IX_WishlistItems_OwnerUserId_CreatedAtUtc", "WishlistItems",
            """("OwnerUserId", "CreatedAtUtc")""");

        BuildIndexConcurrently(migrationBuilder, "IX_WishlistItems_OwnerUserId_UpdatedAtUtc", "WishlistItems",
            """("OwnerUserId", "UpdatedAtUtc")""");

        BuildIndexConcurrently(migrationBuilder, "IX_UpgradeRequests_OwnerUserId_CompletedAtUtc", "UpgradeRequests",
            """("OwnerUserId", "CompletedAtUtc") WHERE "CompletedAtUtc" IS NOT NULL""");

        BuildIndexConcurrently(migrationBuilder, "IX_TrackSyncStates_UpdatedAtUtc_Status", "TrackSyncStates",
            """("UpdatedAtUtc", "Status")""");

        BuildIndexConcurrently(migrationBuilder, "IX_Songs_OwnerUserId_EnrichedAtUtc", "Songs",
            """("OwnerUserId", "EnrichedAtUtc") WHERE "EnrichedAtUtc" IS NOT NULL""");

        BuildIndexConcurrently(migrationBuilder, "IX_Songs_OwnerUserId_LibraryBuildLastAttemptedAtUtc", "Songs",
            """("OwnerUserId", "LibraryBuildLastAttemptedAtUtc") WHERE "LibraryBuildLastAttemptedAtUtc" IS NOT NULL""");

        BuildIndexConcurrently(migrationBuilder, "IX_Songs_OwnerUserId_LibraryBuiltAtUtc", "Songs",
            """("OwnerUserId", "LibraryBuiltAtUtc") WHERE "LibraryBuiltAtUtc" IS NOT NULL""");

        BuildIndexConcurrently(migrationBuilder, "IX_Songs_OwnerUserId_LikedAtUtc", "Songs",
            """("OwnerUserId", "LikedAtUtc") WHERE "LikedAtUtc" IS NOT NULL""");

        BuildIndexConcurrently(migrationBuilder, "IX_Songs_OwnerUserId_LyricsLastAttemptedAtUtc", "Songs",
            """("OwnerUserId", "LyricsLastAttemptedAtUtc") WHERE "LyricsLastAttemptedAtUtc" IS NOT NULL""");

        BuildIndexConcurrently(migrationBuilder, "IX_Songs_OwnerUserId_LyricsSyncCheckedAtUtc", "Songs",
            """("OwnerUserId", "LyricsSyncCheckedAtUtc") WHERE "LyricsSyncCheckedAtUtc" IS NOT NULL""");

        BuildIndexConcurrently(migrationBuilder, "IX_Songs_OwnerUserId_LyricsTranslatedAtUtc", "Songs",
            """("OwnerUserId", "LyricsTranslatedAtUtc") WHERE "LyricsTranslatedAtUtc" IS NOT NULL""");

        BuildIndexConcurrently(migrationBuilder, "IX_Songs_OwnerUserId_ManuallyApprovedAtUtc", "Songs",
            """("OwnerUserId", "ManuallyApprovedAtUtc") WHERE "ManuallyApprovedAtUtc" IS NOT NULL""");

        BuildIndexConcurrently(migrationBuilder, "IX_Songs_OwnerUserId_TranscribedAtUtc", "Songs",
            """("OwnerUserId", "TranscribedAtUtc") WHERE "TranscribedAtUtc" IS NOT NULL""");

        BuildIndexConcurrently(migrationBuilder, "IX_SongMusicVideos_FetchedAtUtc_Status", "SongMusicVideos",
            """("FetchedAtUtc", "Status")""");

        BuildIndexConcurrently(migrationBuilder, "IX_SongDuplicateLinks_OwnerUserId_DetectedAtUtc", "SongDuplicateLinks",
            """("OwnerUserId", "DetectedAtUtc")""");

        BuildIndexConcurrently(migrationBuilder, "IX_SongDuplicateLinks_OwnerUserId_DismissedAtUtc", "SongDuplicateLinks",
            """("OwnerUserId", "DismissedAtUtc") WHERE "DismissedAtUtc" IS NOT NULL""");

        BuildIndexConcurrently(migrationBuilder, "IX_ExportedPlaylists_OwnerUserId_LastGeneratedAtUtc", "ExportedPlaylists",
            """("OwnerUserId", "LastGeneratedAtUtc") WHERE "LastGeneratedAtUtc" IS NOT NULL""");

        BuildIndexConcurrently(migrationBuilder, "IX_AlbumCoverFetchAttempts_LastAttemptAtUtc_Status", "AlbumCoverFetchAttempts",
            """("LastAttemptAtUtc", "Status")""");

        BuildIndexConcurrently(migrationBuilder, "IX_AlbumCompletionStates_OwnerUserId_Status_UpdatedAtUtc", "AlbumCompletionStates",
            """("OwnerUserId", "Status", "UpdatedAtUtc")""");
    }

    private static void BuildIndexConcurrently(MigrationBuilder migrationBuilder, string name, string table, string definition)
    {
        // A failed concurrent build can leave an invalid index with this name. Drop it before
        // creating the index again so a retry cannot silently leave the index unusable.
        migrationBuilder.Sql($"""DROP INDEX CONCURRENTLY IF EXISTS "{name}";""", suppressTransaction: true);
        migrationBuilder.Sql($"""CREATE INDEX CONCURRENTLY "{name}" ON "{table}" {definition};""", suppressTransaction: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_WishlistItems_OwnerUserId_CreatedAtUtc";""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_WishlistItems_OwnerUserId_UpdatedAtUtc";""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_UpgradeRequests_OwnerUserId_CompletedAtUtc";""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_TrackSyncStates_UpdatedAtUtc_Status";""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_Songs_OwnerUserId_EnrichedAtUtc";""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_Songs_OwnerUserId_LibraryBuildLastAttemptedAtUtc";""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_Songs_OwnerUserId_LibraryBuiltAtUtc";""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_Songs_OwnerUserId_LikedAtUtc";""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_Songs_OwnerUserId_LyricsLastAttemptedAtUtc";""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_Songs_OwnerUserId_LyricsSyncCheckedAtUtc";""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_Songs_OwnerUserId_LyricsTranslatedAtUtc";""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_Songs_OwnerUserId_ManuallyApprovedAtUtc";""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_Songs_OwnerUserId_TranscribedAtUtc";""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_SongMusicVideos_FetchedAtUtc_Status";""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_SongDuplicateLinks_OwnerUserId_DetectedAtUtc";""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_SongDuplicateLinks_OwnerUserId_DismissedAtUtc";""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_ExportedPlaylists_OwnerUserId_LastGeneratedAtUtc";""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_AlbumCoverFetchAttempts_LastAttemptAtUtc_Status";""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """DROP INDEX CONCURRENTLY IF EXISTS "IX_AlbumCompletionStates_OwnerUserId_Status_UpdatedAtUtc";""",
            suppressTransaction: true);
    }
}
