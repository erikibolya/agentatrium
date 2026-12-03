using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class M3ProjectSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReviewerRoleName",
                table: "Projects",
                type: "character varying(120)",
                maxLength: 120,
                nullable: false,
                defaultValue: "Reviewer");

            migrationBuilder.AddColumn<string>(
                name: "Model",
                table: "Agents",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ReviewerRoleName",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "Model",
                table: "Agents");
        }
    }
}
