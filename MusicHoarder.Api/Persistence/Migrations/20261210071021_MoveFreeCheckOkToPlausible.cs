using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <summary>
/// Until now the free arithmetic checks saved a pass as <see cref="LyricsSyncStatus.Ok"/>, the status a probe gives
/// timing it heard in place. Those rows move to <see cref="LyricsSyncStatus.Plausible"/>, so the probe sweep still
/// listens to them and nothing reads them as confirmed. Every probe has counted its attempt since the status existed
/// (PR 459), so an Ok with no attempt is the free checks' and an Ok with one is a probe's, which stays. No other
/// status is touched, Corrected rows restored by hand after an audio check included.
///
/// Safe beside the previous API during a start-first deploy: it reads the new value as an unnamed enum number and
/// neither probes nor re-checks it, and an Ok it saves from the free checks after this has run is judged again by
/// the free pass (<see cref="Enrichment.LyricsTimingQueries.WhereDueForFreeTimingCheck"/>).
/// </summary>
public partial class _20261210071021_MoveFreeCheckOkToPlausible : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            UPDATE "Songs" SET "LyricsSyncStatus" = 5
            WHERE "LyricsSyncStatus" = 1 AND "LyricsSyncProbeAttempts" = 0;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // The previous API knows no Plausible; to it, an Ok with no probe attempt is exactly this.
        migrationBuilder.Sql("""
            UPDATE "Songs" SET "LyricsSyncStatus" = 1
            WHERE "LyricsSyncStatus" = 5;
            """);
    }
}
