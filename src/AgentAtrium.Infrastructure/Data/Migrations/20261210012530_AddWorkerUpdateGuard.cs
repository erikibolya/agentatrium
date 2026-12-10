using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkerUpdateGuard : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_WorkerCommands_WorkerId_ActiveUpdate",
                table: "WorkerCommands",
                column: "WorkerId",
                unique: true,
                filter: "\"Kind\" = 'worker.update' AND \"Status\" IN ('Pending', 'Running')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_WorkerCommands_WorkerId_ActiveUpdate",
                table: "WorkerCommands");
        }
    }
}
