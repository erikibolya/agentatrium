using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class SupervisorConcurrencySettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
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

            // Defence in depth: the store and options validate 1..32, and a direct SQL write must
            // not be able to create a row that would make the bounded pool unworkable.
            migrationBuilder.Sql(
                """
                ALTER TABLE "SupervisorSettings"
                ADD CONSTRAINT "ck_supervisor_settings_max_concurrent_runs"
                CHECK ("MaxConcurrentRuns" BETWEEN 1 AND 32);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SupervisorSettings");
        }
    }
}
