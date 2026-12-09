using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddAccountAdministration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DeactivatedAt",
                table: "Accounts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "DeactivatedByAccountId",
                table: "Accounts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RoleChangedAt",
                table: "Accounts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RoleChangedByAccountId",
                table: "Accounts",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Accounts_DeactivatedByAccountId",
                table: "Accounts",
                column: "DeactivatedByAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_Accounts_RoleChangedByAccountId",
                table: "Accounts",
                column: "RoleChangedByAccountId");

            migrationBuilder.AddForeignKey(
                name: "FK_Accounts_Accounts_DeactivatedByAccountId",
                table: "Accounts",
                column: "DeactivatedByAccountId",
                principalTable: "Accounts",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_Accounts_Accounts_RoleChangedByAccountId",
                table: "Accounts",
                column: "RoleChangedByAccountId",
                principalTable: "Accounts",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Accounts_Accounts_DeactivatedByAccountId",
                table: "Accounts");

            migrationBuilder.DropForeignKey(
                name: "FK_Accounts_Accounts_RoleChangedByAccountId",
                table: "Accounts");

            migrationBuilder.DropIndex(
                name: "IX_Accounts_DeactivatedByAccountId",
                table: "Accounts");

            migrationBuilder.DropIndex(
                name: "IX_Accounts_RoleChangedByAccountId",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "DeactivatedAt",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "DeactivatedByAccountId",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "RoleChangedAt",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "RoleChangedByAccountId",
                table: "Accounts");
        }
    }
}
