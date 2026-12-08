using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261208162748_AddHistoryFeedIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_WishlistItems_OwnerUserId_CreatedAtUtc",
            table: "WishlistItems",
            columns: new[] { "OwnerUserId", "CreatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_WishlistItems_OwnerUserId_UpdatedAtUtc",
            table: "WishlistItems",
            columns: new[] { "OwnerUserId", "UpdatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_UpgradeRequests_OwnerUserId_CompletedAtUtc",
            table: "UpgradeRequests",
            columns: new[] { "OwnerUserId", "CompletedAtUtc" },
            filter: "\"CompletedAtUtc\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_TrackSyncStates_UpdatedAtUtc_Status",
            table: "TrackSyncStates",
            columns: new[] { "UpdatedAtUtc", "Status" });

        migrationBuilder.CreateIndex(
            name: "IX_Songs_OwnerUserId_EnrichedAtUtc",
            table: "Songs",
            columns: new[] { "OwnerUserId", "EnrichedAtUtc" },
            filter: "\"EnrichedAtUtc\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_OwnerUserId_LibraryBuildLastAttemptedAtUtc",
            table: "Songs",
            columns: new[] { "OwnerUserId", "LibraryBuildLastAttemptedAtUtc" },
            filter: "\"LibraryBuildLastAttemptedAtUtc\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_OwnerUserId_LibraryBuiltAtUtc",
            table: "Songs",
            columns: new[] { "OwnerUserId", "LibraryBuiltAtUtc" },
            filter: "\"LibraryBuiltAtUtc\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_OwnerUserId_LikedAtUtc",
            table: "Songs",
            columns: new[] { "OwnerUserId", "LikedAtUtc" },
            filter: "\"LikedAtUtc\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_OwnerUserId_LyricsLastAttemptedAtUtc",
            table: "Songs",
            columns: new[] { "OwnerUserId", "LyricsLastAttemptedAtUtc" },
            filter: "\"LyricsLastAttemptedAtUtc\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_OwnerUserId_LyricsSyncCheckedAtUtc",
            table: "Songs",
            columns: new[] { "OwnerUserId", "LyricsSyncCheckedAtUtc" },
            filter: "\"LyricsSyncCheckedAtUtc\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_OwnerUserId_LyricsTranslatedAtUtc",
            table: "Songs",
            columns: new[] { "OwnerUserId", "LyricsTranslatedAtUtc" },
            filter: "\"LyricsTranslatedAtUtc\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_OwnerUserId_ManuallyApprovedAtUtc",
            table: "Songs",
            columns: new[] { "OwnerUserId", "ManuallyApprovedAtUtc" },
            filter: "\"ManuallyApprovedAtUtc\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_OwnerUserId_TranscribedAtUtc",
            table: "Songs",
            columns: new[] { "OwnerUserId", "TranscribedAtUtc" },
            filter: "\"TranscribedAtUtc\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_SongMusicVideos_FetchedAtUtc_Status",
            table: "SongMusicVideos",
            columns: new[] { "FetchedAtUtc", "Status" });

        migrationBuilder.CreateIndex(
            name: "IX_SongDuplicateLinks_OwnerUserId_DetectedAtUtc",
            table: "SongDuplicateLinks",
            columns: new[] { "OwnerUserId", "DetectedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_SongDuplicateLinks_OwnerUserId_DismissedAtUtc",
            table: "SongDuplicateLinks",
            columns: new[] { "OwnerUserId", "DismissedAtUtc" },
            filter: "\"DismissedAtUtc\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_ExportedPlaylists_OwnerUserId_LastGeneratedAtUtc",
            table: "ExportedPlaylists",
            columns: new[] { "OwnerUserId", "LastGeneratedAtUtc" },
            filter: "\"LastGeneratedAtUtc\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_AlbumCoverFetchAttempts_LastAttemptAtUtc_Status",
            table: "AlbumCoverFetchAttempts",
            columns: new[] { "LastAttemptAtUtc", "Status" });

        migrationBuilder.CreateIndex(
            name: "IX_AlbumCompletionStates_OwnerUserId_Status_UpdatedAtUtc",
            table: "AlbumCompletionStates",
            columns: new[] { "OwnerUserId", "Status", "UpdatedAtUtc" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_WishlistItems_OwnerUserId_CreatedAtUtc",
            table: "WishlistItems");

        migrationBuilder.DropIndex(
            name: "IX_WishlistItems_OwnerUserId_UpdatedAtUtc",
            table: "WishlistItems");

        migrationBuilder.DropIndex(
            name: "IX_UpgradeRequests_OwnerUserId_CompletedAtUtc",
            table: "UpgradeRequests");

        migrationBuilder.DropIndex(
            name: "IX_TrackSyncStates_UpdatedAtUtc_Status",
            table: "TrackSyncStates");

        migrationBuilder.DropIndex(
            name: "IX_Songs_OwnerUserId_EnrichedAtUtc",
            table: "Songs");

        migrationBuilder.DropIndex(
            name: "IX_Songs_OwnerUserId_LibraryBuildLastAttemptedAtUtc",
            table: "Songs");

        migrationBuilder.DropIndex(
            name: "IX_Songs_OwnerUserId_LibraryBuiltAtUtc",
            table: "Songs");

        migrationBuilder.DropIndex(
            name: "IX_Songs_OwnerUserId_LikedAtUtc",
            table: "Songs");

        migrationBuilder.DropIndex(
            name: "IX_Songs_OwnerUserId_LyricsLastAttemptedAtUtc",
            table: "Songs");

        migrationBuilder.DropIndex(
            name: "IX_Songs_OwnerUserId_LyricsSyncCheckedAtUtc",
            table: "Songs");

        migrationBuilder.DropIndex(
            name: "IX_Songs_OwnerUserId_LyricsTranslatedAtUtc",
            table: "Songs");

        migrationBuilder.DropIndex(
            name: "IX_Songs_OwnerUserId_ManuallyApprovedAtUtc",
            table: "Songs");

        migrationBuilder.DropIndex(
            name: "IX_Songs_OwnerUserId_TranscribedAtUtc",
            table: "Songs");

        migrationBuilder.DropIndex(
            name: "IX_SongMusicVideos_FetchedAtUtc_Status",
            table: "SongMusicVideos");

        migrationBuilder.DropIndex(
            name: "IX_SongDuplicateLinks_OwnerUserId_DetectedAtUtc",
            table: "SongDuplicateLinks");

        migrationBuilder.DropIndex(
            name: "IX_SongDuplicateLinks_OwnerUserId_DismissedAtUtc",
            table: "SongDuplicateLinks");

        migrationBuilder.DropIndex(
            name: "IX_ExportedPlaylists_OwnerUserId_LastGeneratedAtUtc",
            table: "ExportedPlaylists");

        migrationBuilder.DropIndex(
            name: "IX_AlbumCoverFetchAttempts_LastAttemptAtUtc_Status",
            table: "AlbumCoverFetchAttempts");

        migrationBuilder.DropIndex(
            name: "IX_AlbumCompletionStates_OwnerUserId_Status_UpdatedAtUtc",
            table: "AlbumCompletionStates");
    }
}
