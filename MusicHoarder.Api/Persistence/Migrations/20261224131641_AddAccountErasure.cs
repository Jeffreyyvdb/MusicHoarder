using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <summary>
/// What deleting an account's data needs: when it happened, the ended sessions that tell a phone so, and the
/// triggers that keep a deleted account empty. The SQL is <see cref="DeletedAccountGuard.InstallSql(Microsoft.EntityFrameworkCore.Metadata.IModel)"/>
/// as it was then; see that class.
/// </summary>
public partial class _20261224131641_AddAccountErasure : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "DeletedAtUtc",
            table: "Users",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "DeletedAccountSessions",
            columns: table => new
            {
                SessionHash = table.Column<byte[]>(type: "bytea", maxLength: 32, nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DeletedAccountSessions", x => x.SessionHash);
            });

        migrationBuilder.UpdateData(
            table: "Users",
            keyColumn: "Id",
            keyValue: new Guid("9c0f1e3d-7b6a-4d2e-9c8f-0a1b2c3d4e5f"),
            column: "DeletedAtUtc",
            value: null);

        migrationBuilder.UpdateData(
            table: "Users",
            keyColumn: "Id",
            keyValue: new Guid("d0e1f2a3-b4c5-4d6e-9f80-112233445566"),
            column: "DeletedAtUtc",
            value: null);

        migrationBuilder.CreateIndex(
            name: "IX_DeletedAccountSessions_ExpiresAtUtc",
            table: "DeletedAccountSessions",
            column: "ExpiresAtUtc");

        migrationBuilder.Sql(
            """
            CREATE OR REPLACE FUNCTION "DeletedAccountGuard_OwnerUserId"() RETURNS trigger LANGUAGE plpgsql
              SET search_path FROM CURRENT AS $guard$
            DECLARE
              gone boolean;
            BEGIN
              SELECT bool_or(account."DeletedAtUtc" IS NOT NULL) INTO gone FROM (
                SELECT "DeletedAtUtc" FROM "Users"
                WHERE "Id" IN (NEW."OwnerUserId")
                ORDER BY "Id" FOR KEY SHARE) account;
              IF gone THEN
                RETURN NULL;
              END IF;
              RETURN NEW;
            END
            $guard$;
            CREATE OR REPLACE FUNCTION "DeletedAccountGuard_UserId"() RETURNS trigger LANGUAGE plpgsql
              SET search_path FROM CURRENT AS $guard$
            DECLARE
              gone boolean;
            BEGIN
              SELECT bool_or(account."DeletedAtUtc" IS NOT NULL) INTO gone FROM (
                SELECT "DeletedAtUtc" FROM "Users"
                WHERE "Id" IN (NEW."UserId")
                ORDER BY "Id" FOR KEY SHARE) account;
              IF gone THEN
                RETURN NULL;
              END IF;
              RETURN NEW;
            END
            $guard$;
            CREATE OR REPLACE FUNCTION "DeletedAccountGuard_SenderUserId_VisibleToUserId"() RETURNS trigger LANGUAGE plpgsql
              SET search_path FROM CURRENT AS $guard$
            DECLARE
              gone boolean;
            BEGIN
              SELECT bool_or(account."DeletedAtUtc" IS NOT NULL) INTO gone FROM (
                SELECT "DeletedAtUtc" FROM "Users"
                WHERE "Id" IN (NEW."SenderUserId", NEW."VisibleToUserId")
                ORDER BY "Id" FOR KEY SHARE) account;
              IF gone THEN
                RETURN NULL;
              END IF;
              RETURN NEW;
            END
            $guard$;
            CREATE OR REPLACE FUNCTION "DeletedAccountGuard_ConsumedByUserId_CreatedByUserId"() RETURNS trigger LANGUAGE plpgsql
              SET search_path FROM CURRENT AS $guard$
            DECLARE
              gone boolean;
            BEGIN
              SELECT bool_or(account."DeletedAtUtc" IS NOT NULL) INTO gone FROM (
                SELECT "DeletedAtUtc" FROM "Users"
                WHERE "Id" IN (NEW."ConsumedByUserId", NEW."CreatedByUserId")
                ORDER BY "Id" FOR KEY SHARE) account;
              IF gone THEN
                RETURN NULL;
              END IF;
              RETURN NEW;
            END
            $guard$;
            CREATE OR REPLACE FUNCTION "DeletedAccountGuard_GranteeUserId_OwnerUserId"() RETURNS trigger LANGUAGE plpgsql
              SET search_path FROM CURRENT AS $guard$
            DECLARE
              gone boolean;
            BEGIN
              SELECT bool_or(account."DeletedAtUtc" IS NOT NULL) INTO gone FROM (
                SELECT "DeletedAtUtc" FROM "Users"
                WHERE "Id" IN (NEW."GranteeUserId", NEW."OwnerUserId")
                ORDER BY "Id" FOR KEY SHARE) account;
              IF gone THEN
                RETURN NULL;
              END IF;
              RETURN NEW;
            END
            $guard$;
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "AlbumCompletionStates";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "AlbumCompletionStates"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "ApnsDevices";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "ApnsDevices"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_UserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "ArtistAliases";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "ArtistAliases"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "CanonicalAlbumQualityGrades";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "CanonicalAlbumQualityGrades"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "ChatMessages";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "ChatMessages"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_SenderUserId_VisibleToUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "ChatParticipants";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "ChatParticipants"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_UserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "CleanEditChecks";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "CleanEditChecks"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "DedupDismissals";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "DedupDismissals"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "DirectoryPreferences";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "DirectoryPreferences"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "EnrichmentSnapshots";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "EnrichmentSnapshots"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "ExportedPlaylists";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "ExportedPlaylists"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "FollowedArtists";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "FollowedArtists"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "GraderComparisonRuns";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "GraderComparisonRuns"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "GraderTrialLabels";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "GraderTrialLabels"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "InboxNameSuggestionSets";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "InboxNameSuggestionSets"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "InboxNameSuggestions";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "InboxNameSuggestions"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "IngestRuns";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "IngestRuns"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "Invites";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "Invites"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_ConsumedByUserId_CreatedByUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "LibraryShareGrants";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "LibraryShareGrants"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_GranteeUserId_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "LibraryWriteEvents";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "LibraryWriteEvents"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "ListeningEvents";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "ListeningEvents"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_UserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "MagicLinkTokens";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "MagicLinkTokens"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_UserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "PlaybackSessions";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "PlaybackSessions"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "Playlists";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "Playlists"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "ScrobbleOutboxItems";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "ScrobbleOutboxItems"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_UserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "Sessions";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "Sessions"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_UserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "ShareVisits";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "ShareVisits"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "SongDuplicateLinks";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "SongDuplicateLinks"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "SongQualityGrades";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "SongQualityGrades"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "SongReports";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "SongReports"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "SongShares";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "SongShares"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "SongSkips";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "SongSkips"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_UserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "Songs";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "Songs"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "SpotifyLikeMirrors";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "SpotifyLikeMirrors"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "SpotifySettings";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "SpotifySettings"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "SpotifyTrackLibraryMatches";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "SpotifyTrackLibraryMatches"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "UpgradeRequests";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "UpgradeRequests"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "UserScrobbleSettings";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "UserScrobbleSettings"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "UserSongStates";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "UserSongStates"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_UserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "WebAuthnCredentials";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "WebAuthnCredentials"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_UserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "WebPushSubscriptions";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "WebPushSubscriptions"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_UserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "WishlistItems";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "WishlistItems"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "WishlistSources";
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "WishlistSources"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            CREATE OR REPLACE FUNCTION "DeletedAccountSongs"() RETURNS trigger LANGUAGE plpgsql
              SET search_path FROM CURRENT AS $guard$
            BEGIN
              IF EXISTS (SELECT 1 FROM "Users" WHERE "Id" = NEW."OwnerUserId" AND "DeletedAtUtc" IS NOT NULL) THEN
                NEW."DeletedAtUtc" := OLD."DeletedAtUtc";
                NEW."LikedAtUtc" := NULL;
                NEW."PlayCount" := 0;
                NEW."LastPlayedAtUtc" := NULL;
                NEW."LikeLastSyncedValue" := NULL;
                NEW."LikeLastSyncedTarget" := NULL;
              END IF;
              RETURN NEW;
            END
            $guard$;
            DROP TRIGGER IF EXISTS "DeletedAccountSongs" ON "Songs";
            CREATE TRIGGER "DeletedAccountSongs" BEFORE UPDATE ON "Songs"
              FOR EACH ROW WHEN (OLD."DeletedAtUtc" IS NOT NULL AND (NEW."DeletedAtUtc" IS NULL
                OR NEW."LikedAtUtc" IS NOT NULL OR NEW."PlayCount" <> 0 OR NEW."LastPlayedAtUtc" IS NOT NULL
                OR NEW."LikeLastSyncedValue" IS NOT NULL OR NEW."LikeLastSyncedTarget" IS NOT NULL))
              EXECUTE FUNCTION "DeletedAccountSongs"();

            CREATE OR REPLACE FUNCTION "DeletedAccountChats"() RETURNS trigger LANGUAGE plpgsql
              SET search_path FROM CURRENT AS $guard$
            BEGIN
              IF EXISTS (SELECT 1 FROM "Users" WHERE "Id" = NEW."UserId" AND "DeletedAtUtc" IS NOT NULL) THEN
                NEW."LastReadAtUtc" := NULL;
              END IF;
              RETURN NEW;
            END
            $guard$;
            DROP TRIGGER IF EXISTS "DeletedAccountChats" ON "ChatParticipants";
            CREATE TRIGGER "DeletedAccountChats" BEFORE UPDATE ON "ChatParticipants"
              FOR EACH ROW WHEN (NEW."LastReadAtUtc" IS NOT NULL) EXECUTE FUNCTION "DeletedAccountChats"();

            CREATE OR REPLACE FUNCTION "DeletedAccountStays"() RETURNS trigger LANGUAGE plpgsql AS $guard$
            BEGIN
              RETURN OLD;
            END
            $guard$;
            DROP TRIGGER IF EXISTS "DeletedAccountStays" ON "Users";
            CREATE TRIGGER "DeletedAccountStays" BEFORE UPDATE ON "Users"
              FOR EACH ROW WHEN (OLD."DeletedAtUtc" IS NOT NULL) EXECUTE FUNCTION "DeletedAccountStays"();
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            DROP TRIGGER IF EXISTS "DeletedAccountChats" ON "ChatParticipants";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "AlbumCompletionStates";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "ApnsDevices";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "ArtistAliases";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "CanonicalAlbumQualityGrades";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "ChatMessages";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "ChatParticipants";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "CleanEditChecks";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "DedupDismissals";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "DirectoryPreferences";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "EnrichmentSnapshots";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "ExportedPlaylists";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "FollowedArtists";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "GraderComparisonRuns";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "GraderTrialLabels";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "InboxNameSuggestionSets";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "InboxNameSuggestions";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "IngestRuns";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "Invites";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "LibraryShareGrants";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "LibraryWriteEvents";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "ListeningEvents";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "MagicLinkTokens";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "PlaybackSessions";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "Playlists";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "ScrobbleOutboxItems";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "Sessions";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "ShareVisits";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "SongDuplicateLinks";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "SongQualityGrades";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "SongReports";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "SongShares";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "SongSkips";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "Songs";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "SpotifyLikeMirrors";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "SpotifySettings";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "SpotifyTrackLibraryMatches";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "UpgradeRequests";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "UserScrobbleSettings";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "UserSongStates";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "WebAuthnCredentials";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "WebPushSubscriptions";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "WishlistItems";
            DROP TRIGGER IF EXISTS "DeletedAccountGuard" ON "WishlistSources";
            DROP TRIGGER IF EXISTS "DeletedAccountSongs" ON "Songs";
            DROP TRIGGER IF EXISTS "DeletedAccountStays" ON "Users";
            DROP FUNCTION IF EXISTS "DeletedAccountChats"();
            DROP FUNCTION IF EXISTS "DeletedAccountGuard_ConsumedByUserId_CreatedByUserId"();
            DROP FUNCTION IF EXISTS "DeletedAccountGuard_GranteeUserId_OwnerUserId"();
            DROP FUNCTION IF EXISTS "DeletedAccountGuard_OwnerUserId"();
            DROP FUNCTION IF EXISTS "DeletedAccountGuard_SenderUserId_VisibleToUserId"();
            DROP FUNCTION IF EXISTS "DeletedAccountGuard_UserId"();
            DROP FUNCTION IF EXISTS "DeletedAccountSongs"();
            DROP FUNCTION IF EXISTS "DeletedAccountStays"();
            """);

        migrationBuilder.DropTable(
            name: "DeletedAccountSessions");

        migrationBuilder.DropColumn(
            name: "DeletedAtUtc",
            table: "Users");
    }
}
