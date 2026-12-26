using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <summary>Drops the Jev grader trial's tables, removed with the trial: its answers and its human labels.</summary>
[BreaksRunningVersion("The version before it, which removed the grader trial, no longer reads or writes these tables.")]
public partial class _20261226155332_DropGraderTrial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "GraderComparisonRuns");

        migrationBuilder.DropTable(
            name: "GraderTrialLabels");

        // The trial's saved on/off switch. The provider module it names no longer exists.
        migrationBuilder.Sql("""DELETE FROM "ProviderModuleSettings" WHERE "ModuleId" = 'ai-grading:jev';""");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "GraderComparisonRuns",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                Arm = table.Column<int>(type: "integer", nullable: false),
                Attempts = table.Column<int>(type: "integer", nullable: true),
                CostUsd = table.Column<decimal>(type: "numeric(18,9)", precision: 18, scale: 9, nullable: true),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                Error = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                ErrorCode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                FlagProbability = table.Column<double>(type: "double precision", nullable: true),
                FullStateBytes = table.Column<int>(type: "integer", nullable: true),
                InputFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                InputTokens = table.Column<int>(type: "integer", nullable: true),
                IssueCodesJson = table.Column<string>(type: "text", nullable: true),
                LatencyMs = table.Column<int>(type: "integer", nullable: true),
                Model = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                OutputTokens = table.Column<int>(type: "integer", nullable: true),
                OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                ProbabilitiesJson = table.Column<string>(type: "text", nullable: true),
                Score = table.Column<int>(type: "integer", nullable: true),
                Source = table.Column<int>(type: "integer", nullable: false),
                StateBytes = table.Column<int>(type: "integer", nullable: true),
                StateShed = table.Column<bool>(type: "boolean", nullable: false),
                SubjectId = table.Column<int>(type: "integer", nullable: false),
                SubjectKind = table.Column<int>(type: "integer", nullable: false),
                Summary = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                UnsupportedIdentity = table.Column<double>(type: "double precision", nullable: true),
                Verdict = table.Column<int>(type: "integer", nullable: true),
                Version = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_GraderComparisonRuns", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "GraderTrialLabels",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                InputFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Label = table.Column<int>(type: "integer", nullable: false),
                LabeledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                Stratum = table.Column<int>(type: "integer", nullable: false),
                SubjectId = table.Column<int>(type: "integer", nullable: false),
                SubjectKind = table.Column<int>(type: "integer", nullable: false),
                UnsupportedIdentity = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_GraderTrialLabels", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_GraderComparisonRuns_OwnerUserId_CreatedAtUtc",
            table: "GraderComparisonRuns",
            columns: new[] { "OwnerUserId", "CreatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_GraderComparisonRuns_SubjectKind_SubjectId_InputFingerprint~",
            table: "GraderComparisonRuns",
            columns: new[] { "SubjectKind", "SubjectId", "InputFingerprint", "Arm", "Model" });

        migrationBuilder.CreateIndex(
            name: "IX_GraderTrialLabels_OwnerUserId_SubjectKind_SubjectId_InputFi~",
            table: "GraderTrialLabels",
            columns: new[] { "OwnerUserId", "SubjectKind", "SubjectId", "InputFingerprint" },
            unique: true);

        // AddAccountErasure put this guard on every table that names an account.
        migrationBuilder.Sql("""
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "GraderComparisonRuns"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            CREATE TRIGGER "DeletedAccountGuard" BEFORE INSERT ON "GraderTrialLabels"
              FOR EACH ROW EXECUTE FUNCTION "DeletedAccountGuard_OwnerUserId"();
            """);
    }
}
