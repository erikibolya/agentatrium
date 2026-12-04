using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class InfrastructureAttemptBudget : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AgentAttempts",
                table: "TaskItems",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "InfrastructureAttempts",
                table: "TaskItems",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            // Existing rows already spent their claim attempts; start the normal agent budget from
            // the same number so a migration never grants fresh attempts. The infrastructure
            // counter starts at zero.
            migrationBuilder.Sql(
                """
                UPDATE "TaskItems"
                SET "AgentAttempts" = "Attempts";
                """);

            migrationBuilder.Sql(
                """
                ALTER TABLE "TaskItems"
                ADD CONSTRAINT "ck_task_items_attempt_counters_non_negative"
                CHECK ("Attempts" >= 0 AND "AgentAttempts" >= 0 AND "InfrastructureAttempts" >= 0);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                ALTER TABLE "TaskItems"
                DROP CONSTRAINT IF EXISTS "ck_task_items_attempt_counters_non_negative";
                """);

            migrationBuilder.DropColumn(
                name: "AgentAttempts",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "InfrastructureAttempts",
                table: "TaskItems");
        }
    }
}
