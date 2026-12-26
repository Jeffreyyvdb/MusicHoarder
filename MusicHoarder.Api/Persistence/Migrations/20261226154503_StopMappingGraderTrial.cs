using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <summary>
/// Takes GraderComparisonRuns and GraderTrialLabels out of the model and leaves the tables: the
/// version that is still running during the deploy writes to them, and deletes from them when it
/// erases an account. A later migration drops them.
/// </summary>
public partial class _20261226154503_StopMappingGraderTrial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
    }
}
