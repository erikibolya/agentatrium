using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class M2QueueAndRuns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "AvailableAt",
                table: "TaskItems",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "now()");

            migrationBuilder.AddColumn<string>(
                name: "LeaseOwner",
                table: "TaskItems",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LeaseUntil",
                table: "TaskItems",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StopDetail",
                table: "TaskItems",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StopReason",
                table: "TaskItems",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Attempt",
                table: "Runs",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<string>(
                name: "BranchName",
                table: "Runs",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CommitSha",
                table: "Runs",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DiffStat",
                table: "Runs",
                type: "character varying(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FailureReason",
                table: "Runs",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Feedback",
                table: "Runs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PromptText",
                table: "Runs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UsageJson",
                table: "Runs",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VerifyCommand",
                table: "Runs",
                type: "character varying(2048)",
                maxLength: 2048,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "VerifyDurationMs",
                table: "Runs",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "VerifyExitCode",
                table: "Runs",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VerifyStderr",
                table: "Runs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VerifyStdout",
                table: "Runs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WorktreePath",
                table: "Runs",
                type: "character varying(1024)",
                maxLength: 1024,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "DailyBudgetUsd",
                table: "Projects",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WorktreeRoot",
                table: "Projects",
                type: "character varying(1024)",
                maxLength: 1024,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ProjectLoops",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    StopReason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    StopDetail = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DeadlineAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    LastHeartbeatAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProjectLoops", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ProjectLoops_Projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "Projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProjectLoops_ProjectId",
                table: "ProjectLoops",
                column: "ProjectId",
                unique: true);

            // Legacy databases predate the queue invariants. Repair that data before the unique
            // indexes exist, without deleting anything:
            // - every run gets a stable attempt number per task, oldest first;
            // - TaskItems.Attempts is lifted to the highest run attempt so a supervisor that
            //   derives the next attempt from it cannot collide with ux_runs_task_attempt;
            // - if a task somehow has more than one active run, the newest (StartedAt, then Id)
            //   stays active and the older ones are closed as Failed. Starting, Running and
            //   WaitingForApproval all allow the Failed state in RunStateMachine;
            // - pending approvals attached to those superseded runs are expired and stamped with
            //   DecidedAt, so no approvable row points at a dead run.
            migrationBuilder.Sql(
                """
                WITH ranked AS (
                    SELECT "Id",
                           row_number() OVER (PARTITION BY "TaskId" ORDER BY "StartedAt", "Id") AS rn
                    FROM "Runs"
                )
                UPDATE "Runs" AS r
                SET "Attempt" = ranked.rn::int
                FROM ranked
                WHERE r."Id" = ranked."Id";
                """);

            migrationBuilder.Sql(
                """
                UPDATE "TaskItems" AS t
                SET "Attempts" = GREATEST(t."Attempts", r."MaxAttempt")
                FROM (
                    SELECT "TaskId", MAX("Attempt") AS "MaxAttempt"
                    FROM "Runs"
                    GROUP BY "TaskId"
                ) AS r
                WHERE t."Id" = r."TaskId";
                """);

            // This runs before the runs are closed: the ranking uses the active statuses, which
            // are still intact at this point.
            migrationBuilder.Sql(
                """
                WITH ranked AS (
                    SELECT "Id",
                           row_number() OVER (
                               PARTITION BY "TaskId"
                               ORDER BY "StartedAt" DESC, "Id" DESC
                           ) AS rn
                    FROM "Runs"
                    WHERE "Status" IN ('Starting', 'Running', 'WaitingForApproval')
                )
                UPDATE "Approvals" AS a
                SET "Status" = 'Expired',
                    "DecidedAt" = now()
                FROM ranked
                WHERE a."RunId" = ranked."Id"
                  AND ranked.rn > 1
                  AND a."Status" = 'Pending';
                """);

            migrationBuilder.Sql(
                """
                WITH ranked AS (
                    SELECT "Id",
                           row_number() OVER (
                               PARTITION BY "TaskId"
                               ORDER BY "StartedAt" DESC, "Id" DESC
                           ) AS rn
                    FROM "Runs"
                    WHERE "Status" IN ('Starting', 'Running', 'WaitingForApproval')
                )
                UPDATE "Runs" AS r
                SET "Status" = 'Failed',
                    "EndedAt" = now(),
                    "FailureReason" = 'SupersededByMigration',
                    "Summary" = CASE
                        WHEN r."Summary" IS NULL OR r."Summary" = '' THEN
                            'Superseded by the M2 migration: a newer active run already exists for this task.'
                        ELSE
                            r."Summary" || E'\n\nSuperseded by the M2 migration: a newer active run already exists for this task.'
                    END
                FROM ranked
                WHERE r."Id" = ranked."Id" AND ranked.rn > 1;
                """);

            // These indexes are deliberately not part of the EF model, so they are created and
            // dropped here by hand. The claim index matches the queue order in the spec; the
            // lease index serves lease expiry scans. The active-run indexes enforce one live run
            // per task and one row per attempt.
            migrationBuilder.Sql(
                """
                CREATE INDEX "ix_tasks_claim" ON "TaskItems" ("ProjectId", "Priority", "CreatedAt", "AvailableAt") WHERE "Status" = 'Ready';
                """);

            migrationBuilder.Sql(
                """
                CREATE INDEX "ix_tasks_lease" ON "TaskItems" ("LeaseUntil") WHERE "LeaseUntil" IS NOT NULL;
                """);

            migrationBuilder.Sql(
                """
                CREATE UNIQUE INDEX "ux_runs_active_task" ON "Runs" ("TaskId") WHERE "Status" IN ('Starting', 'Running', 'WaitingForApproval');
                """);

            migrationBuilder.Sql(
                """
                CREATE UNIQUE INDEX "ux_runs_task_attempt" ON "Runs" ("TaskId", "Attempt");
                """);

            migrationBuilder.Sql(
                """
                CREATE INDEX "ix_runs_active" ON "Runs" ("Status", "StartedAt") WHERE "Status" IN ('Starting', 'Running', 'WaitingForApproval');
                """);

            // Every project that existed before the loop table gets a durable Stopped row. A new
            // database has no projects yet, so the seed creates the same row after migrating.
            migrationBuilder.Sql(
                """
                INSERT INTO "ProjectLoops" ("Id", "ProjectId", "Status", "UpdatedAt", "UpdatedBy")
                SELECT gen_random_uuid(), p."Id", 'Stopped', now(), 'migration'
                FROM "Projects" AS p
                WHERE NOT EXISTS (
                    SELECT 1 FROM "ProjectLoops" AS l WHERE l."ProjectId" = p."Id"
                );
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Down reverses the schema only. The Up data repair (attempt renumbering,
            // TaskItems.Attempts reconciliation, expired approvals and closed superseded runs)
            // stays in place; the M2 columns are dropped together with their values. Take a backup
            // before downgrading a real installation.
            // Drop the hand-written indexes before the columns they reference disappear.
            migrationBuilder.Sql(
                """
                DROP INDEX IF EXISTS "ix_runs_active";
                DROP INDEX IF EXISTS "ux_runs_task_attempt";
                DROP INDEX IF EXISTS "ux_runs_active_task";
                DROP INDEX IF EXISTS "ix_tasks_lease";
                DROP INDEX IF EXISTS "ix_tasks_claim";
                """);

            migrationBuilder.DropTable(
                name: "ProjectLoops");

            migrationBuilder.DropColumn(
                name: "AvailableAt",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "LeaseOwner",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "LeaseUntil",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "StopDetail",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "StopReason",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "Attempt",
                table: "Runs");

            migrationBuilder.DropColumn(
                name: "BranchName",
                table: "Runs");

            migrationBuilder.DropColumn(
                name: "CommitSha",
                table: "Runs");

            migrationBuilder.DropColumn(
                name: "DiffStat",
                table: "Runs");

            migrationBuilder.DropColumn(
                name: "FailureReason",
                table: "Runs");

            migrationBuilder.DropColumn(
                name: "Feedback",
                table: "Runs");

            migrationBuilder.DropColumn(
                name: "PromptText",
                table: "Runs");

            migrationBuilder.DropColumn(
                name: "UsageJson",
                table: "Runs");

            migrationBuilder.DropColumn(
                name: "VerifyCommand",
                table: "Runs");

            migrationBuilder.DropColumn(
                name: "VerifyDurationMs",
                table: "Runs");

            migrationBuilder.DropColumn(
                name: "VerifyExitCode",
                table: "Runs");

            migrationBuilder.DropColumn(
                name: "VerifyStderr",
                table: "Runs");

            migrationBuilder.DropColumn(
                name: "VerifyStdout",
                table: "Runs");

            migrationBuilder.DropColumn(
                name: "WorktreePath",
                table: "Runs");

            migrationBuilder.DropColumn(
                name: "DailyBudgetUsd",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "WorktreeRoot",
                table: "Projects");
        }
    }
}
