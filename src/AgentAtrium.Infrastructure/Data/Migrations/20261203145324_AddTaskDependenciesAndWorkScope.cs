using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTaskDependenciesAndWorkScope : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Existing rows are backfilled by the column default: dependencies become an empty
            // jsonb array and WorkScope stays NULL (an independent task). No data repair needed.
            migrationBuilder.AddColumn<string>(
                name: "DependsOnTaskIds",
                table: "TaskItems",
                type: "jsonb",
                nullable: false,
                defaultValueSql: "'[]'::jsonb");

            migrationBuilder.AddColumn<string>(
                name: "WorkScope",
                table: "TaskItems",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DependsOnTaskIds",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "WorkScope",
                table: "TaskItems");
        }
    }
}
