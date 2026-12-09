using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddRetryGuidance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RetryGuidance",
                table: "TaskItems",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RetryGuidanceActor",
                table: "TaskItems",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RetryGuidanceAppliedAt",
                table: "TaskItems",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RetryGuidancePending",
                table: "TaskItems",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RetryGuidanceUpdatedAt",
                table: "TaskItems",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RetryGuidance",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "RetryGuidanceActor",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "RetryGuidanceAppliedAt",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "RetryGuidancePending",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "RetryGuidanceUpdatedAt",
                table: "TaskItems");
        }
    }
}
