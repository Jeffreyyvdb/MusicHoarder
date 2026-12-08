using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <summary>
/// Builds the 19 history-feed indexes concurrently outside EF's migration transaction so
/// upgrading large libraries does not hold write locks on Songs or the history tables.
/// Each statement runs with <c>suppressTransaction: true</c> as required by PostgreSQL for
/// <c>CREATE/DROP INDEX CONCURRENTLY</c>, and uses <c>IF [NOT] EXISTS</c> so an interrupted
/// run can be safely retried on next startup.
/// </summary>
public partial class _20261208162748_AddHistoryFeedIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_WishlistItems_OwnerUserId_CreatedAtUtc" ON "WishlistItems" ("OwnerUserId", "CreatedAtUtc");""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_WishlistItems_OwnerUserId_UpdatedAtUtc" ON "WishlistItems" ("OwnerUserId", "UpdatedAtUtc");""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_UpgradeRequests_OwnerUserId_CompletedAtUtc" ON "UpgradeRequests" ("OwnerUserId", "CompletedAtUtc") WHERE "CompletedAtUtc" IS NOT NULL;""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_TrackSyncStates_UpdatedAtUtc_Status" ON "TrackSyncStates" ("UpdatedAtUtc", "Status");""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_Songs_OwnerUserId_EnrichedAtUtc" ON "Songs" ("OwnerUserId", "EnrichedAtUtc") WHERE "EnrichedAtUtc" IS NOT NULL;""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_Songs_OwnerUserId_LibraryBuildLastAttemptedAtUtc" ON "Songs" ("OwnerUserId", "LibraryBuildLastAttemptedAtUtc") WHERE "LibraryBuildLastAttemptedAtUtc" IS NOT NULL;""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_Songs_OwnerUserId_LibraryBuiltAtUtc" ON "Songs" ("OwnerUserId", "LibraryBuiltAtUtc") WHERE "LibraryBuiltAtUtc" IS NOT NULL;""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_Songs_OwnerUserId_LikedAtUtc" ON "Songs" ("OwnerUserId", "LikedAtUtc") WHERE "LikedAtUtc" IS NOT NULL;""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_Songs_OwnerUserId_LyricsLastAttemptedAtUtc" ON "Songs" ("OwnerUserId", "LyricsLastAttemptedAtUtc") WHERE "LyricsLastAttemptedAtUtc" IS NOT NULL;""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_Songs_OwnerUserId_LyricsSyncCheckedAtUtc" ON "Songs" ("OwnerUserId", "LyricsSyncCheckedAtUtc") WHERE "LyricsSyncCheckedAtUtc" IS NOT NULL;""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_Songs_OwnerUserId_LyricsTranslatedAtUtc" ON "Songs" ("OwnerUserId", "LyricsTranslatedAtUtc") WHERE "LyricsTranslatedAtUtc" IS NOT NULL;""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_Songs_OwnerUserId_ManuallyApprovedAtUtc" ON "Songs" ("OwnerUserId", "ManuallyApprovedAtUtc") WHERE "ManuallyApprovedAtUtc" IS NOT NULL;""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_Songs_OwnerUserId_TranscribedAtUtc" ON "Songs" ("OwnerUserId", "TranscribedAtUtc") WHERE "TranscribedAtUtc" IS NOT NULL;""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_SongMusicVideos_FetchedAtUtc_Status" ON "SongMusicVideos" ("FetchedAtUtc", "Status");""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_SongDuplicateLinks_OwnerUserId_DetectedAtUtc" ON "SongDuplicateLinks" ("OwnerUserId", "DetectedAtUtc");""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_SongDuplicateLinks_OwnerUserId_DismissedAtUtc" ON "SongDuplicateLinks" ("OwnerUserId", "DismissedAtUtc") WHERE "DismissedAtUtc" IS NOT NULL;""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_ExportedPlaylists_OwnerUserId_LastGeneratedAtUtc" ON "ExportedPlaylists" ("OwnerUserId", "LastGeneratedAtUtc") WHERE "LastGeneratedAtUtc" IS NOT NULL;""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_AlbumCoverFetchAttempts_LastAttemptAtUtc_Status" ON "AlbumCoverFetchAttempts" ("LastAttemptAtUtc", "Status");""",
            suppressTransaction: true);

        migrationBuilder.Sql(
            """CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_AlbumCompletionStates_OwnerUserId_Status_UpdatedAtUtc" ON "AlbumCompletionStates" ("OwnerUserId", "Status", "UpdatedAtUtc");""",
            suppressTransaction: true);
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
