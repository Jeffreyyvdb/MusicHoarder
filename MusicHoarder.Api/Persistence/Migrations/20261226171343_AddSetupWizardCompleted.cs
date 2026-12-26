using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261226171343_AddSetupWizardCompleted : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """ALTER TABLE "RuntimeSettings" ADD COLUMN IF NOT EXISTS "SetupWizardCompleted" boolean;""");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """ALTER TABLE "RuntimeSettings" DROP COLUMN IF EXISTS "SetupWizardCompleted";""");
    }
}
