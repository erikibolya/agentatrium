using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddMetricsDashboard : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MetricsSettings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    MinCompletedTasks = table.Column<int>(type: "integer", nullable: false),
                    LookbackDays = table.Column<int>(type: "integer", nullable: false),
                    SustainedWindowDays = table.Column<int>(type: "integer", nullable: false),
                    UtilizationThresholdPercent = table.Column<int>(type: "integer", nullable: false),
                    QueueWaitThresholdMinutes = table.Column<int>(type: "integer", nullable: false),
                    ExtraAgents = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MetricsSettings", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_tasks_project_completed",
                table: "TaskItems",
                columns: new[] { "ProjectId", "CompletedAt" },
                filter: "\"CompletedAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_tasks_project_created",
                table: "TaskItems",
                columns: new[] { "ProjectId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "ix_runs_started_ended",
                table: "Runs",
                columns: new[] { "StartedAt", "EndedAt" });

            migrationBuilder.CreateIndex(
                name: "ix_approvals_kind_created",
                table: "Approvals",
                columns: new[] { "Kind", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MetricsSettings");

            migrationBuilder.DropIndex(
                name: "ix_tasks_project_completed",
                table: "TaskItems");

            migrationBuilder.DropIndex(
                name: "ix_tasks_project_created",
                table: "TaskItems");

            migrationBuilder.DropIndex(
                name: "ix_runs_started_ended",
                table: "Runs");

            migrationBuilder.DropIndex(
                name: "ix_approvals_kind_created",
                table: "Approvals");
        }
    }
}
