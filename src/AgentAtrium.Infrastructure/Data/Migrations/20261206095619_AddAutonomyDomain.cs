using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddAutonomyDomain : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "AutonomyProposalId",
                table: "TaskItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AutonomySessionId",
                table: "TaskItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AutonomySchedules",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Objective = table.Column<string>(type: "text", nullable: false),
                    Recurrence = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    TimeZoneId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    StartAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    EndAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    IntervalMinutes = table.Column<int>(type: "integer", nullable: true),
                    DaysOfWeek = table.Column<int>(type: "integer", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AutonomySchedules", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AutonomySchedules_Projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "Projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AutonomySessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    ScheduleId = table.Column<Guid>(type: "uuid", nullable: true),
                    OccurrenceKey = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    ScheduledFor = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Objective = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    EndedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Summary = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    Error = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AutonomySessions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AutonomySessions_AutonomySchedules_ScheduleId",
                        column: x => x.ScheduleId,
                        principalTable: "AutonomySchedules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_AutonomySessions_Projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "Projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AutonomyProposals",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Title = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Summary = table.Column<string>(type: "text", nullable: false),
                    Rationale = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DecidedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AutonomyProposals", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AutonomyProposals_AutonomySessions_SessionId",
                        column: x => x.SessionId,
                        principalTable: "AutonomySessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AutonomyReports",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Title = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Body = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AutonomyReports", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AutonomyReports_AutonomySessions_SessionId",
                        column: x => x.SessionId,
                        principalTable: "AutonomySessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AutonomyDecisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProposalId = table.Column<Guid>(type: "uuid", nullable: true),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Actor = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Rationale = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AutonomyDecisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AutonomyDecisions_AutonomyProposals_ProposalId",
                        column: x => x.ProposalId,
                        principalTable: "AutonomyProposals",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_AutonomyDecisions_AutonomySessions_SessionId",
                        column: x => x.SessionId,
                        principalTable: "AutonomySessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TaskItems_AutonomyProposalId",
                table: "TaskItems",
                column: "AutonomyProposalId");

            migrationBuilder.CreateIndex(
                name: "IX_TaskItems_AutonomySessionId",
                table: "TaskItems",
                column: "AutonomySessionId");

            migrationBuilder.CreateIndex(
                name: "IX_AutonomyDecisions_SessionId_CreatedAt",
                table: "AutonomyDecisions",
                columns: new[] { "SessionId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "ux_autonomy_decisions_proposal",
                table: "AutonomyDecisions",
                column: "ProposalId",
                unique: true,
                filter: "\"ProposalId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_autonomy_proposals_status_created",
                table: "AutonomyProposals",
                columns: new[] { "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "ux_autonomy_proposals_session",
                table: "AutonomyProposals",
                column: "SessionId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AutonomyReports_SessionId_CreatedAt",
                table: "AutonomyReports",
                columns: new[] { "SessionId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "ix_autonomy_sessions_project_status_scheduled",
                table: "AutonomySessions",
                columns: new[] { "ProjectId", "Status", "ScheduledFor" });

            migrationBuilder.CreateIndex(
                name: "ux_autonomy_sessions_schedule_occurrence",
                table: "AutonomySessions",
                columns: new[] { "ScheduleId", "OccurrenceKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AutonomySchedules_ProjectId_Name",
                table: "AutonomySchedules",
                columns: new[] { "ProjectId", "Name" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_TaskItems_AutonomyProposals_AutonomyProposalId",
                table: "TaskItems",
                column: "AutonomyProposalId",
                principalTable: "AutonomyProposals",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_TaskItems_AutonomySessions_AutonomySessionId",
                table: "TaskItems",
                column: "AutonomySessionId",
                principalTable: "AutonomySessions",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_TaskItems_AutonomyProposals_AutonomyProposalId",
                table: "TaskItems");

            migrationBuilder.DropForeignKey(
                name: "FK_TaskItems_AutonomySessions_AutonomySessionId",
                table: "TaskItems");

            migrationBuilder.DropTable(
                name: "AutonomyDecisions");

            migrationBuilder.DropTable(
                name: "AutonomyReports");

            migrationBuilder.DropTable(
                name: "AutonomyProposals");

            migrationBuilder.DropTable(
                name: "AutonomySessions");

            migrationBuilder.DropTable(
                name: "AutonomySchedules");

            migrationBuilder.DropIndex(
                name: "IX_TaskItems_AutonomyProposalId",
                table: "TaskItems");

            migrationBuilder.DropIndex(
                name: "IX_TaskItems_AutonomySessionId",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "AutonomyProposalId",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "AutonomySessionId",
                table: "TaskItems");
        }
    }
}
