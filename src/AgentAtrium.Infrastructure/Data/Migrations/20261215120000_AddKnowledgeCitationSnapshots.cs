using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddKnowledgeCitationSnapshots : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "EntryId",
                table: "KnowledgeCitations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "EntryVersion",
                table: "KnowledgeCitations",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<string>(
                name: "Marker",
                table: "KnowledgeCitations",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<Guid>(
                name: "SourceRunId",
                table: "KnowledgeCitations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SourceTaskId",
                table: "KnowledgeCitations",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeCitations_EntryId",
                table: "KnowledgeCitations",
                column: "EntryId");

            migrationBuilder.AddForeignKey(
                name: "FK_KnowledgeCitations_KnowledgeEntries_EntryId",
                table: "KnowledgeCitations",
                column: "EntryId",
                principalTable: "KnowledgeEntries",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_KnowledgeCitations_KnowledgeEntries_EntryId",
                table: "KnowledgeCitations");

            migrationBuilder.DropIndex(
                name: "IX_KnowledgeCitations_EntryId",
                table: "KnowledgeCitations");

            migrationBuilder.DropColumn(
                name: "EntryId",
                table: "KnowledgeCitations");

            migrationBuilder.DropColumn(
                name: "EntryVersion",
                table: "KnowledgeCitations");

            migrationBuilder.DropColumn(
                name: "Marker",
                table: "KnowledgeCitations");

            migrationBuilder.DropColumn(
                name: "SourceRunId",
                table: "KnowledgeCitations");

            migrationBuilder.DropColumn(
                name: "SourceTaskId",
                table: "KnowledgeCitations");
        }
    }
}
