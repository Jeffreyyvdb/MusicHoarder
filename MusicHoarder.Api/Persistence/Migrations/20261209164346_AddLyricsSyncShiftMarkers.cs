using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <summary>
/// Songs record when the timing probe shifted their LRC and which version of the probe did, so the repair of the
/// unsound probe's shifts can tell them from the fixed probe's. Neither is a name, so the Songs NameVersion
/// ignores both, like the offset beside them.
/// </summary>
public partial class _20261209164346_AddLyricsSyncShiftMarkers : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "LyricsSyncShiftProbeVersion",
            table: "Songs",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "LyricsSyncShiftedAtUtc",
            table: "Songs",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.Sql("""
            CREATE OR REPLACE FUNCTION "Songs_RowVersions"() RETURNS trigger LANGUAGE plpgsql
              SET search_path FROM CURRENT AS $rowversions$
            DECLARE
              was jsonb;
              becomes jsonb;
              "ListVersionIgnores" CONSTANT text[] := ARRAY['EnrichedAtUtc', 'EnrichmentLastAttemptedAtUtc', 'LastWrittenAtUtc', 'LastWrittenTagsJson', 'LibraryBuildAttempts', 'LibraryBuildLastAttemptedAtUtc', 'LyricsFetchAttempts', 'LyricsLastAttemptedAtUtc', 'LyricsNextRecheckAfterUtc', 'LyricsSyncCheckedAtUtc', 'LyricsSyncConfidence', 'LyricsSyncProbeAttempts', 'PreviousDestinationPath']::text[];
              "NameVersionIgnores" CONSTANT text[] := ARRAY['CoverUpdatedAtUtc', 'DestinationPath', 'EnrichedAtUtc', 'EnrichmentLastAttemptedAtUtc', 'HasCoverArt', 'HasNonBlankPlainLyrics', 'HasNonBlankSyncedLyrics', 'HasPlainLyrics', 'HasSyncedLyrics', 'HasTranscribedLyrics', 'LastPlayedAtUtc', 'LastWrittenAtUtc', 'LastWrittenTagsJson', 'LibraryBuildAttempts', 'LibraryBuildError', 'LibraryBuildLastAttemptedAtUtc', 'LibraryBuildStatus', 'LibraryBuiltAtUtc', 'LikeLastSyncedValue', 'LikedAtUtc', 'LyricsFetchAttempts', 'LyricsLastAttemptedAtUtc', 'LyricsNextRecheckAfterUtc', 'LyricsOrigin', 'LyricsStatus', 'LyricsSyncCheckedAtUtc', 'LyricsSyncConfidence', 'LyricsSyncIssue', 'LyricsSyncOffsetMs', 'LyricsSyncProbeAttempts', 'LyricsSyncShiftProbeVersion', 'LyricsSyncShiftedAtUtc', 'LyricsSyncStatus', 'LyricsTextChangedAtUtc', 'PlainLyrics', 'PlayCount', 'PreviousDestinationPath', 'SyncedLyrics', 'TranscribedAtUtc', 'TranscribedPlainLyrics', 'TranscribedSyncedLyrics', 'TranscriptionError', 'TranscriptionStatus', 'TranscriptionWordsStampUtc']::text[];
            BEGIN
              IF TG_OP = 'INSERT' THEN
                NEW."ListVersion" := nextval('"RowVersions"');
                NEW."NameVersion" := nextval('"RowVersions"');
                RETURN NEW;
              END IF;
              NEW."ListVersion" := OLD."ListVersion";
              NEW."NameVersion" := OLD."NameVersion";
              was := to_jsonb(OLD);
              becomes := to_jsonb(NEW);
              IF (becomes - "ListVersionIgnores") IS DISTINCT FROM (was - "ListVersionIgnores") THEN
                NEW."ListVersion" := nextval('"RowVersions"');
              END IF;
              IF (becomes - "NameVersionIgnores") IS DISTINCT FROM (was - "NameVersionIgnores") THEN
                NEW."NameVersion" := nextval('"RowVersions"');
              END IF;
              RETURN NEW;
            END
            $rowversions$;
            DROP TRIGGER IF EXISTS "Songs_RowVersions" ON "Songs";
            CREATE TRIGGER "Songs_RowVersions" BEFORE INSERT OR UPDATE ON "Songs"
              FOR EACH ROW EXECUTE FUNCTION "Songs_RowVersions"();
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE OR REPLACE FUNCTION "Songs_RowVersions"() RETURNS trigger LANGUAGE plpgsql
              SET search_path FROM CURRENT AS $rowversions$
            DECLARE
              was jsonb;
              becomes jsonb;
              "ListVersionIgnores" CONSTANT text[] := ARRAY['EnrichedAtUtc', 'EnrichmentLastAttemptedAtUtc', 'LastWrittenAtUtc', 'LastWrittenTagsJson', 'LibraryBuildAttempts', 'LibraryBuildLastAttemptedAtUtc', 'LyricsFetchAttempts', 'LyricsLastAttemptedAtUtc', 'LyricsNextRecheckAfterUtc', 'LyricsSyncCheckedAtUtc', 'LyricsSyncConfidence', 'LyricsSyncProbeAttempts', 'PreviousDestinationPath']::text[];
              "NameVersionIgnores" CONSTANT text[] := ARRAY['CoverUpdatedAtUtc', 'DestinationPath', 'EnrichedAtUtc', 'EnrichmentLastAttemptedAtUtc', 'HasCoverArt', 'HasNonBlankPlainLyrics', 'HasNonBlankSyncedLyrics', 'HasPlainLyrics', 'HasSyncedLyrics', 'HasTranscribedLyrics', 'LastPlayedAtUtc', 'LastWrittenAtUtc', 'LastWrittenTagsJson', 'LibraryBuildAttempts', 'LibraryBuildError', 'LibraryBuildLastAttemptedAtUtc', 'LibraryBuildStatus', 'LibraryBuiltAtUtc', 'LikeLastSyncedValue', 'LikedAtUtc', 'LyricsFetchAttempts', 'LyricsLastAttemptedAtUtc', 'LyricsNextRecheckAfterUtc', 'LyricsOrigin', 'LyricsStatus', 'LyricsSyncCheckedAtUtc', 'LyricsSyncConfidence', 'LyricsSyncIssue', 'LyricsSyncOffsetMs', 'LyricsSyncProbeAttempts', 'LyricsSyncStatus', 'LyricsTextChangedAtUtc', 'PlainLyrics', 'PlayCount', 'PreviousDestinationPath', 'SyncedLyrics', 'TranscribedAtUtc', 'TranscribedPlainLyrics', 'TranscribedSyncedLyrics', 'TranscriptionError', 'TranscriptionStatus', 'TranscriptionWordsStampUtc']::text[];
            BEGIN
              IF TG_OP = 'INSERT' THEN
                NEW."ListVersion" := nextval('"RowVersions"');
                NEW."NameVersion" := nextval('"RowVersions"');
                RETURN NEW;
              END IF;
              NEW."ListVersion" := OLD."ListVersion";
              NEW."NameVersion" := OLD."NameVersion";
              was := to_jsonb(OLD);
              becomes := to_jsonb(NEW);
              IF (becomes - "ListVersionIgnores") IS DISTINCT FROM (was - "ListVersionIgnores") THEN
                NEW."ListVersion" := nextval('"RowVersions"');
              END IF;
              IF (becomes - "NameVersionIgnores") IS DISTINCT FROM (was - "NameVersionIgnores") THEN
                NEW."NameVersion" := nextval('"RowVersions"');
              END IF;
              RETURN NEW;
            END
            $rowversions$;
            DROP TRIGGER IF EXISTS "Songs_RowVersions" ON "Songs";
            CREATE TRIGGER "Songs_RowVersions" BEFORE INSERT OR UPDATE ON "Songs"
              FOR EACH ROW EXECUTE FUNCTION "Songs_RowVersions"();
            """);

        migrationBuilder.DropColumn(
            name: "LyricsSyncShiftProbeVersion",
            table: "Songs");

        migrationBuilder.DropColumn(
            name: "LyricsSyncShiftedAtUtc",
            table: "Songs");
    }
}
