using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class M3ReviewAutonomy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReviewMode",
                table: "Projects",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "Human");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ReviewMode",
                table: "Projects");
        }
    }
}
