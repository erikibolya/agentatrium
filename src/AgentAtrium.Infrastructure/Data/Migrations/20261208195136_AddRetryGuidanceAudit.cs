using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddRetryGuidanceAudit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RetryGuidanceAudits",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: true),
                    Actor = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    PreviousGuidance = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    PreviousGuidanceActor = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    PreviousGuidanceUpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    PreviousGuidancePending = table.Column<bool>(type: "boolean", nullable: false),
                    PreviousGuidanceAppliedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Guidance = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    GuidanceActor = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    GuidanceUpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    GuidancePending = table.Column<bool>(type: "boolean", nullable: false),
                    GuidanceAppliedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    GuidanceReplaced = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RetryGuidanceAudits", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RetryGuidanceAudits_Runs_RunId",
                        column: x => x.RunId,
                        principalTable: "Runs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_RetryGuidanceAudits_TaskItems_TaskId",
                        column: x => x.TaskId,
                        principalTable: "TaskItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RetryGuidanceAudits_RunId",
                table: "RetryGuidanceAudits",
                column: "RunId");

            migrationBuilder.CreateIndex(
                name: "IX_RetryGuidanceAudits_TaskId_CreatedAt",
                table: "RetryGuidanceAudits",
                columns: new[] { "TaskId", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RetryGuidanceAudits");
        }
    }
}
