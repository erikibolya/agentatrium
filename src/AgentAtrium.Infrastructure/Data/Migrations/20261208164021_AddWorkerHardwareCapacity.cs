using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkerHardwareCapacity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "EffectiveSessionCapacity",
                table: "Workers",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "HardwareProbedAt",
                table: "Workers",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HardwareProfileJson",
                table: "Workers",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RecommendedSessionCapacity",
                table: "Workers",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SessionCapacityOverride",
                table: "Workers",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EffectiveSessionCapacity",
                table: "Workers");

            migrationBuilder.DropColumn(
                name: "HardwareProbedAt",
                table: "Workers");

            migrationBuilder.DropColumn(
                name: "HardwareProfileJson",
                table: "Workers");

            migrationBuilder.DropColumn(
                name: "RecommendedSessionCapacity",
                table: "Workers");

            migrationBuilder.DropColumn(
                name: "SessionCapacityOverride",
                table: "Workers");
        }
    }
}
