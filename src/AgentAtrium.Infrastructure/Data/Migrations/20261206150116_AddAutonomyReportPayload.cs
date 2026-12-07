using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddAutonomyReportPayload : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ContentHash",
                table: "AutonomyReports",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "GeneratedAt",
                table: "AutonomyReports",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

            migrationBuilder.AddColumn<string>(
                name: "PayloadJson",
                table: "AutonomyReports",
                type: "jsonb",
                nullable: false,
                defaultValue: "{}");

            migrationBuilder.AddColumn<string>(
                name: "SchemaVersion",
                table: "AutonomyReports",
                type: "character varying(40)",
                maxLength: 40,
                nullable: false,
                defaultValue: "autonomy-report/v1");

            migrationBuilder.AddColumn<string>(
                name: "Trigger",
                table: "AutonomyReports",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "on_demand");

            migrationBuilder.AddColumn<int>(
                name: "Version",
                table: "AutonomyReports",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            // A pre-existing report row has no version history. The column default assigns every
            // such row version 1, so renumber them per session before the unique index is created;
            // otherwise a session with more than one old report would fail the migration.
            migrationBuilder.Sql(
                """
                WITH ranked AS (
                    SELECT "Id",
                           ROW_NUMBER() OVER (
                               PARTITION BY "SessionId"
                               ORDER BY "CreatedAt", "Id"
                           ) AS version
                    FROM "AutonomyReports"
                )
                UPDATE "AutonomyReports" AS report
                SET "Version" = ranked.version
                FROM ranked
                WHERE report."Id" = ranked."Id"
                  AND report."Version" <> ranked.version;
                """);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "WindowEnd",
                table: "AutonomyReports",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "WindowStart",
                table: "AutonomyReports",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ux_autonomy_reports_session_version",
                table: "AutonomyReports",
                columns: new[] { "SessionId", "Version" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_autonomy_reports_session_version",
                table: "AutonomyReports");

            migrationBuilder.DropColumn(
                name: "ContentHash",
                table: "AutonomyReports");

            migrationBuilder.DropColumn(
                name: "GeneratedAt",
                table: "AutonomyReports");

            migrationBuilder.DropColumn(
                name: "PayloadJson",
                table: "AutonomyReports");

            migrationBuilder.DropColumn(
                name: "SchemaVersion",
                table: "AutonomyReports");

            migrationBuilder.DropColumn(
                name: "Trigger",
                table: "AutonomyReports");

            migrationBuilder.DropColumn(
                name: "Version",
                table: "AutonomyReports");

            migrationBuilder.DropColumn(
                name: "WindowEnd",
                table: "AutonomyReports");

            migrationBuilder.DropColumn(
                name: "WindowStart",
                table: "AutonomyReports");
        }
    }
}
