using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <summary>
/// WishlistSources' ListVersion stops ignoring TracksRecordedAtUtc: the library lists now read
/// whether a source was ever recorded, and the sync writes that column once instead of on every read.
/// </summary>
public partial class _20261207160234_WishlistSourceRecordedOnceIsVisible : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE OR REPLACE FUNCTION "WishlistSources_RowVersions"() RETURNS trigger LANGUAGE plpgsql
              SET search_path FROM CURRENT AS $rowversions$
            DECLARE
              was jsonb;
              becomes jsonb;
              "ListVersionIgnores" CONSTANT text[] := ARRAY['LastSyncedAtUtc', 'RemoteChecksum']::text[];
            BEGIN
              IF TG_OP = 'INSERT' THEN
                NEW."ListVersion" := nextval('"RowVersions"');
                RETURN NEW;
              END IF;
              NEW."ListVersion" := OLD."ListVersion";
              was := to_jsonb(OLD);
              becomes := to_jsonb(NEW);
              IF (becomes - "ListVersionIgnores") IS DISTINCT FROM (was - "ListVersionIgnores") THEN
                NEW."ListVersion" := nextval('"RowVersions"');
              END IF;
              RETURN NEW;
            END
            $rowversions$;
            DROP TRIGGER IF EXISTS "WishlistSources_RowVersions" ON "WishlistSources";
            CREATE TRIGGER "WishlistSources_RowVersions" BEFORE INSERT OR UPDATE ON "WishlistSources"
              FOR EACH ROW EXECUTE FUNCTION "WishlistSources_RowVersions"();
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE OR REPLACE FUNCTION "WishlistSources_RowVersions"() RETURNS trigger LANGUAGE plpgsql
              SET search_path FROM CURRENT AS $rowversions$
            DECLARE
              was jsonb;
              becomes jsonb;
              "ListVersionIgnores" CONSTANT text[] := ARRAY['LastSyncedAtUtc', 'RemoteChecksum', 'TracksRecordedAtUtc']::text[];
            BEGIN
              IF TG_OP = 'INSERT' THEN
                NEW."ListVersion" := nextval('"RowVersions"');
                RETURN NEW;
              END IF;
              NEW."ListVersion" := OLD."ListVersion";
              was := to_jsonb(OLD);
              becomes := to_jsonb(NEW);
              IF (becomes - "ListVersionIgnores") IS DISTINCT FROM (was - "ListVersionIgnores") THEN
                NEW."ListVersion" := nextval('"RowVersions"');
              END IF;
              RETURN NEW;
            END
            $rowversions$;
            DROP TRIGGER IF EXISTS "WishlistSources_RowVersions" ON "WishlistSources";
            CREATE TRIGGER "WishlistSources_RowVersions" BEFORE INSERT OR UPDATE ON "WishlistSources"
              FOR EACH ROW EXECUTE FUNCTION "WishlistSources_RowVersions"();
            """);
    }
}
