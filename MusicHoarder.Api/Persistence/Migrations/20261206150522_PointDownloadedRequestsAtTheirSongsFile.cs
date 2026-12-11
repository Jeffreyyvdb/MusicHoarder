using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <summary>
/// Data only. A quality upgrade or a synced replacement moved a song to a new file but left the
/// downloaded requests linked to it naming the old one, which can come back at the same content-store
/// path when anyone stores those bytes again. Points each such request at its song's file, as
/// <see cref="Download.WishlistDownloadProcessor.FollowMovedSongAsync"/> now does when a song moves.
/// A request whose song path is longer than its column names no file, as that method leaves it.
/// </summary>
public partial class _20261206150522_PointDownloadedRequestsAtTheirSongsFile : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            UPDATE "WishlistItems" AS w
            SET "DownloadedFilePath" = CASE WHEN length(s."SourcePath") <= 2048 THEN s."SourcePath" END,
                "UpdatedAtUtc" = now()
            FROM "Songs" AS s
            WHERE w."DownloadedSongId" = s."Id"
              AND w."OwnerUserId" = s."OwnerUserId"
              AND w."DownloadedFilePath" IS NOT NULL
              AND w."DownloadedFilePath" <> s."SourcePath";
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Data repair: the old paths named files the songs no longer play.
    }
}
