using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTaskCreator : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "CreatedByAccountId",
                table: "TaskItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_TaskItems_CreatedByAccountId",
                table: "TaskItems",
                column: "CreatedByAccountId");

            migrationBuilder.AddForeignKey(
                name: "FK_TaskItems_Accounts_CreatedByAccountId",
                table: "TaskItems",
                column: "CreatedByAccountId",
                principalTable: "Accounts",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_TaskItems_Accounts_CreatedByAccountId",
                table: "TaskItems");

            migrationBuilder.DropIndex(
                name: "IX_TaskItems_CreatedByAccountId",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "CreatedByAccountId",
                table: "TaskItems");
        }
    }
}
