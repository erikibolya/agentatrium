using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class RosterCapacityAndAgentLook : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SupervisorSettings");

            migrationBuilder.AddColumn<Guid>(
                name: "ClaimedAgentId",
                table: "TaskItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Avatar",
                table: "Agents",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "sprout");

            migrationBuilder.CreateIndex(
                name: "IX_TaskItems_ClaimedAgentId",
                table: "TaskItems",
                column: "ClaimedAgentId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TaskItems_ClaimedAgentId",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "ClaimedAgentId",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "Avatar",
                table: "Agents");

            migrationBuilder.CreateTable(
                name: "SupervisorSettings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    MaxConcurrentRuns = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SupervisorSettings", x => x.Id);
                });
        }
    }
}
