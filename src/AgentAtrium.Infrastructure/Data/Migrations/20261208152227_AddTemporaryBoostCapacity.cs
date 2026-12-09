using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTemporaryBoostCapacity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "OpenCodeLaneCapacity",
                table: "Workers",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "TemporaryBoostId",
                table: "Agents",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "TemporaryBoosts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    Mode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RequestedAgents = table.Column<int>(type: "integer", nullable: false),
                    GrantedAgents = table.Column<int>(type: "integer", nullable: false),
                    Roles = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'[]'::jsonb"),
                    TaskSetTaskIds = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'[]'::jsonb"),
                    Warning = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    CreatedBy = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    StoppedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    StatusChangedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastEvaluatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TemporaryBoosts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TemporaryBoosts_Projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "Projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TemporaryBoostEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BoostId = table.Column<Guid>(type: "uuid", nullable: false),
                    Type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Actor = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Detail = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    PayloadJson = table.Column<string>(type: "jsonb", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TemporaryBoostEvents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TemporaryBoostEvents_TemporaryBoosts_BoostId",
                        column: x => x.BoostId,
                        principalTable: "TemporaryBoosts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Agents_TemporaryBoostId",
                table: "Agents",
                column: "TemporaryBoostId");

            migrationBuilder.CreateIndex(
                name: "IX_TemporaryBoostEvents_BoostId_CreatedAt",
                table: "TemporaryBoostEvents",
                columns: new[] { "BoostId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_TemporaryBoosts_ProjectId_Status",
                table: "TemporaryBoosts",
                columns: new[] { "ProjectId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_TemporaryBoosts_Status_ExpiresAt",
                table: "TemporaryBoosts",
                columns: new[] { "Status", "ExpiresAt" });

            migrationBuilder.AddForeignKey(
                name: "FK_Agents_TemporaryBoosts_TemporaryBoostId",
                table: "Agents",
                column: "TemporaryBoostId",
                principalTable: "TemporaryBoosts",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Agents_TemporaryBoosts_TemporaryBoostId",
                table: "Agents");

            migrationBuilder.DropTable(
                name: "TemporaryBoostEvents");

            migrationBuilder.DropTable(
                name: "TemporaryBoosts");

            migrationBuilder.DropIndex(
                name: "IX_Agents_TemporaryBoostId",
                table: "Agents");

            migrationBuilder.DropColumn(
                name: "OpenCodeLaneCapacity",
                table: "Workers");

            migrationBuilder.DropColumn(
                name: "TemporaryBoostId",
                table: "Agents");
        }
    }
}
