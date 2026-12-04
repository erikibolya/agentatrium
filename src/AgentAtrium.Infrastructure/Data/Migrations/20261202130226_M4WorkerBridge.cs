using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class M4WorkerBridge : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PathMappingsJson",
                table: "Workers",
                type: "jsonb",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.AddColumn<Guid>(
                name: "WorkerId",
                table: "Runs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "DefaultWorkerId",
                table: "Projects",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "WorkerId",
                table: "Agents",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "WorkerCommands",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkerId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    PayloadJson = table.Column<string>(type: "jsonb", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ResultJson = table.Column<string>(type: "jsonb", nullable: true),
                    Error = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkerCommands", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WorkerCommands_Workers_WorkerId",
                        column: x => x.WorkerId,
                        principalTable: "Workers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Runs_WorkerId",
                table: "Runs",
                column: "WorkerId");

            migrationBuilder.CreateIndex(
                name: "IX_Projects_DefaultWorkerId",
                table: "Projects",
                column: "DefaultWorkerId");

            migrationBuilder.CreateIndex(
                name: "IX_Agents_WorkerId",
                table: "Agents",
                column: "WorkerId");

            migrationBuilder.CreateIndex(
                name: "IX_WorkerCommands_WorkerId_Status_CreatedAt",
                table: "WorkerCommands",
                columns: new[] { "WorkerId", "Status", "CreatedAt" });

            migrationBuilder.AddForeignKey(
                name: "FK_Agents_Workers_WorkerId",
                table: "Agents",
                column: "WorkerId",
                principalTable: "Workers",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_Projects_Workers_DefaultWorkerId",
                table: "Projects",
                column: "DefaultWorkerId",
                principalTable: "Workers",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_Runs_Workers_WorkerId",
                table: "Runs",
                column: "WorkerId",
                principalTable: "Workers",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Agents_Workers_WorkerId",
                table: "Agents");

            migrationBuilder.DropForeignKey(
                name: "FK_Projects_Workers_DefaultWorkerId",
                table: "Projects");

            migrationBuilder.DropForeignKey(
                name: "FK_Runs_Workers_WorkerId",
                table: "Runs");

            migrationBuilder.DropTable(
                name: "WorkerCommands");

            migrationBuilder.DropIndex(
                name: "IX_Runs_WorkerId",
                table: "Runs");

            migrationBuilder.DropIndex(
                name: "IX_Projects_DefaultWorkerId",
                table: "Projects");

            migrationBuilder.DropIndex(
                name: "IX_Agents_WorkerId",
                table: "Agents");

            migrationBuilder.DropColumn(
                name: "PathMappingsJson",
                table: "Workers");

            migrationBuilder.DropColumn(
                name: "WorkerId",
                table: "Runs");

            migrationBuilder.DropColumn(
                name: "DefaultWorkerId",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "WorkerId",
                table: "Agents");
        }
    }
}
