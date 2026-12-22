using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261222175008_AddScrobblingSettingsAndOutbox : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ScrobbleOutboxItems",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                Provider = table.Column<int>(type: "integer", nullable: false),
                SongId = table.Column<int>(type: "integer", nullable: false),
                Title = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                Artist = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                Album = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                AlbumArtist = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                TrackNumber = table.Column<int>(type: "integer", nullable: true),
                DurationSeconds = table.Column<int>(type: "integer", nullable: true),
                MusicBrainzRecordingId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                MusicBrainzReleaseId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                PlayedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                Status = table.Column<int>(type: "integer", nullable: false),
                AttemptCount = table.Column<int>(type: "integer", nullable: false),
                NextAttemptAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                DeliveredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastError = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ScrobbleOutboxItems", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "UserScrobbleSettings",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                LastFmUsername = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                LastFmSessionKey = table.Column<string>(type: "text", nullable: true),
                LastFmConnectedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                ListenBrainzBaseUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                ListenBrainzToken = table.Column<string>(type: "text", nullable: true),
                ListenBrainzUsername = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                ListenBrainzConnectedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                SendNowPlaying = table.Column<bool>(type: "boolean", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UserScrobbleSettings", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ScrobbleOutboxItems_Status_NextAttemptAtUtc",
            table: "ScrobbleOutboxItems",
            columns: new[] { "Status", "NextAttemptAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_ScrobbleOutboxItems_UserId_Provider_Status",
            table: "ScrobbleOutboxItems",
            columns: new[] { "UserId", "Provider", "Status" });

        migrationBuilder.CreateIndex(
            name: "IX_ScrobbleOutboxItems_UserId_Status_CreatedAtUtc",
            table: "ScrobbleOutboxItems",
            columns: new[] { "UserId", "Status", "CreatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_UserScrobbleSettings_OwnerUserId",
            table: "UserScrobbleSettings",
            column: "OwnerUserId",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ScrobbleOutboxItems");

        migrationBuilder.DropTable(
            name: "UserScrobbleSettings");
    }
}
