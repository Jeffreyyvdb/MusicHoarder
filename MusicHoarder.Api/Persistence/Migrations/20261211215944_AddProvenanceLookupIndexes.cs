using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261211215944_AddProvenanceLookupIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_SpotifyTrackLibraryMatches_OwnerUserId_MatchedSongId",
            table: "SpotifyTrackLibraryMatches",
            columns: new[] { "OwnerUserId", "MatchedSongId" },
            filter: "\"Source\" = 'liked_sync' AND \"SpotifyAddedAtUtc\" IS NOT NULL AND \"MatchedSongId\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Songs_OwnerUserId_AcquisitionIntent_NormalizedAlbumKey",
            table: "Songs",
            columns: new[] { "OwnerUserId", "AcquisitionIntent", "NormalizedAlbumKey" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_SpotifyTrackLibraryMatches_OwnerUserId_MatchedSongId",
            table: "SpotifyTrackLibraryMatches");

        migrationBuilder.DropIndex(
            name: "IX_Songs_OwnerUserId_AcquisitionIntent_NormalizedAlbumKey",
            table: "Songs");
    }
}
