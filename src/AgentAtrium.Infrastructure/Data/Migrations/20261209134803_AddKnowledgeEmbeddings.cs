using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddKnowledgeEmbeddings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "EmbeddedAt",
                table: "KnowledgeEntries",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EmbeddingError",
                table: "KnowledgeEntries",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EmbeddingFailure",
                table: "KnowledgeEntries",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EmbeddingModel",
                table: "KnowledgeEntries",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EmbeddingStatus",
                table: "KnowledgeEntries",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "NotRequested");

            migrationBuilder.AddColumn<float[]>(
                name: "EmbeddingVector",
                table: "KnowledgeEntries",
                type: "real[]",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EmbeddedAt",
                table: "KnowledgeEntries");

            migrationBuilder.DropColumn(
                name: "EmbeddingError",
                table: "KnowledgeEntries");

            migrationBuilder.DropColumn(
                name: "EmbeddingFailure",
                table: "KnowledgeEntries");

            migrationBuilder.DropColumn(
                name: "EmbeddingModel",
                table: "KnowledgeEntries");

            migrationBuilder.DropColumn(
                name: "EmbeddingStatus",
                table: "KnowledgeEntries");

            migrationBuilder.DropColumn(
                name: "EmbeddingVector",
                table: "KnowledgeEntries");
        }
    }
}
