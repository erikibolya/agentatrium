using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddProjectPublishPolicy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PublishBatchMaxAgeMinutes",
                table: "Projects",
                type: "integer",
                nullable: false,
                defaultValue: 60);

            migrationBuilder.AddColumn<int>(
                name: "PublishBatchMinCommits",
                table: "Projects",
                type: "integer",
                nullable: false,
                defaultValue: 5);

            migrationBuilder.AddColumn<string>(
                name: "PublishPolicy",
                table: "Projects",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Stable");

            migrationBuilder.CreateTable(
                name: "ProjectSyncStates",
                columns: table => new
                {
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkerId = table.Column<Guid>(type: "uuid", nullable: true),
                    State = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Message = table.Column<string>(type: "text", nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CheckoutState = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    CheckoutDefaultBranch = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    CheckoutCurrentBranch = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    CheckoutHeadSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CheckoutUpstreamRef = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CheckoutUpstreamSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CheckoutAhead = table.Column<int>(type: "integer", nullable: false),
                    CheckoutBehind = table.Column<int>(type: "integer", nullable: false),
                    CheckoutDetail = table.Column<string>(type: "text", nullable: true),
                    OldestUnpublishedCommitAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Branch = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CommitSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PullRequestUrl = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    SupersededBranches = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'[]'::jsonb"),
                    BackupBranches = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'[]'::jsonb"),
                    SupersededPullRequests = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'[]'::jsonb"),
                    Error = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    PublishPolicy = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    PendingCommitCount = table.Column<int>(type: "integer", nullable: false),
                    OldestPendingCommitAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    WaitingReason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    NextTriggerAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastTrigger = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    LastPublishAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ManualPublishRequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ManualPublishRequestedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ManualPublishCompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProjectSyncStates", x => x.ProjectId);
                    table.ForeignKey(
                        name: "FK_ProjectSyncStates_Projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "Projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_projects_publish_batch_max_age",
                table: "Projects",
                sql: "\"PublishBatchMaxAgeMinutes\" BETWEEN 1 AND 1440");

            migrationBuilder.AddCheckConstraint(
                name: "ck_projects_publish_batch_min_commits",
                table: "Projects",
                sql: "\"PublishBatchMinCommits\" BETWEEN 1 AND 100");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProjectSyncStates");

            migrationBuilder.DropCheckConstraint(
                name: "ck_projects_publish_batch_max_age",
                table: "Projects");

            migrationBuilder.DropCheckConstraint(
                name: "ck_projects_publish_batch_min_commits",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "PublishBatchMaxAgeMinutes",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "PublishBatchMinCommits",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "PublishPolicy",
                table: "Projects");
        }
    }
}
