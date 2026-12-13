using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkerTestSuiteCapacity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "EffectiveTestSuiteCapacity",
                table: "Workers",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReportedTestSuiteCapacity",
                table: "Workers",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TestSuiteCapacityOverride",
                table: "Workers",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EffectiveTestSuiteCapacity",
                table: "Workers");

            migrationBuilder.DropColumn(
                name: "ReportedTestSuiteCapacity",
                table: "Workers");

            migrationBuilder.DropColumn(
                name: "TestSuiteCapacityOverride",
                table: "Workers");
        }
    }
}
