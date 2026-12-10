using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTemporaryBoostTeam : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "TeamId",
                table: "TemporaryBoosts",
                type: "uuid",
                nullable: true);

            // Every boost that predates the column joins its project's default team, the same team
            // the AddProjectTeams backfill put its externalists in. A manual database with no team
            // keeps the null value instead of inventing one.
            migrationBuilder.Sql(
                """
                UPDATE "TemporaryBoosts" AS boost
                SET "TeamId" = team."Id"
                FROM "Teams" AS team
                WHERE boost."TeamId" IS NULL
                  AND team."ProjectId" = boost."ProjectId"
                  AND team."IsDefault";

                UPDATE "Agents" AS agent
                SET "TeamId" = boost."TeamId"
                FROM "TemporaryBoosts" AS boost
                WHERE agent."TemporaryBoostId" = boost."Id"
                  AND boost."TeamId" IS NOT NULL
                  AND agent."TeamId" IS DISTINCT FROM boost."TeamId";
                """);

            migrationBuilder.CreateIndex(
                name: "ix_boosts_team_id",
                table: "TemporaryBoosts",
                column: "TeamId");

            migrationBuilder.CreateIndex(
                name: "IX_TemporaryBoosts_TeamId_ProjectId",
                table: "TemporaryBoosts",
                columns: new[] { "TeamId", "ProjectId" });

            migrationBuilder.AddForeignKey(
                name: "FK_TemporaryBoosts_Teams_TeamId_ProjectId",
                table: "TemporaryBoosts",
                columns: new[] { "TeamId", "ProjectId" },
                principalTable: "Teams",
                principalColumns: new[] { "Id", "ProjectId" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_TemporaryBoosts_Teams_TeamId_ProjectId",
                table: "TemporaryBoosts");

            migrationBuilder.DropIndex(
                name: "ix_boosts_team_id",
                table: "TemporaryBoosts");

            migrationBuilder.DropIndex(
                name: "IX_TemporaryBoosts_TeamId_ProjectId",
                table: "TemporaryBoosts");

            migrationBuilder.DropColumn(
                name: "TeamId",
                table: "TemporaryBoosts");
        }
    }
}
