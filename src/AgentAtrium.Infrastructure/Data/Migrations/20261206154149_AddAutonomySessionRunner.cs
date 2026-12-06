using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddAutonomySessionRunner : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_autonomy_proposals_session",
                table: "AutonomyProposals");

            migrationBuilder.AddColumn<decimal>(
                name: "BudgetCapUsd",
                table: "AutonomySchedules",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 25m);

            migrationBuilder.AddColumn<int>(
                name: "DurationMinutes",
                table: "AutonomySchedules",
                type: "integer",
                nullable: false,
                defaultValue: 60);

            migrationBuilder.AddColumn<int>(
                name: "MaxProposals",
                table: "AutonomySchedules",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<decimal>(
                name: "BudgetCapUsd",
                table: "AutonomySessions",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 25m);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "EndsAt",
                table: "AutonomySessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MaxProposals",
                table: "AutonomySessions",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<string>(
                name: "StopReason",
                table: "AutonomySessions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Ordinal",
                table: "AutonomyProposals",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.CreateIndex(
                name: "ux_autonomy_proposals_session_ordinal",
                table: "AutonomyProposals",
                columns: new[] { "SessionId", "Ordinal" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_autonomy_proposals_session_ordinal",
                table: "AutonomyProposals");

            migrationBuilder.DropColumn(
                name: "BudgetCapUsd",
                table: "AutonomySchedules");

            migrationBuilder.DropColumn(
                name: "DurationMinutes",
                table: "AutonomySchedules");

            migrationBuilder.DropColumn(
                name: "MaxProposals",
                table: "AutonomySchedules");

            migrationBuilder.DropColumn(
                name: "BudgetCapUsd",
                table: "AutonomySessions");

            migrationBuilder.DropColumn(
                name: "EndsAt",
                table: "AutonomySessions");

            migrationBuilder.DropColumn(
                name: "MaxProposals",
                table: "AutonomySessions");

            migrationBuilder.DropColumn(
                name: "StopReason",
                table: "AutonomySessions");

            migrationBuilder.DropColumn(
                name: "Ordinal",
                table: "AutonomyProposals");

            migrationBuilder.CreateIndex(
                name: "ux_autonomy_proposals_session",
                table: "AutonomyProposals",
                column: "SessionId",
                unique: true);
        }
    }
}
