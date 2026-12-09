using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddKnowledgeCuration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "KnowledgeEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    Scope = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    RoleId = table.Column<Guid>(type: "uuid", nullable: true),
                    Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    NormalizedTitle = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Body = table.Column<string>(type: "character varying(20000)", maxLength: 20000, nullable: false),
                    Tags = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'[]'::jsonb"),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Pinned = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    SourceKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    SourceTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    SourceRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    Author = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    AuthorAccountId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ApprovedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ApprovedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SupersededById = table.Column<Guid>(type: "uuid", nullable: true),
                    RevisionOfEntryId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReviewAfter = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false, defaultValue: 1)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KnowledgeEntries", x => x.Id);
                    table.CheckConstraint("ck_knowledge_entries_scope_role", "(\"Scope\" = 'Role' AND \"RoleId\" IS NOT NULL) OR (\"Scope\" = 'Project' AND \"RoleId\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_KnowledgeEntries_KnowledgeEntries_RevisionOfEntryId",
                        column: x => x.RevisionOfEntryId,
                        principalTable: "KnowledgeEntries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_KnowledgeEntries_KnowledgeEntries_SupersededById",
                        column: x => x.SupersededById,
                        principalTable: "KnowledgeEntries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_KnowledgeEntries_Projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "Projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_KnowledgeEntries_Roles_RoleId",
                        column: x => x.RoleId,
                        principalTable: "Roles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "KnowledgeEntryAudits",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    KnowledgeEntryId = table.Column<Guid>(type: "uuid", nullable: false),
                    Action = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Actor = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Detail = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    RelatedEntryId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KnowledgeEntryAudits", x => x.Id);
                    table.ForeignKey(
                        name: "FK_KnowledgeEntryAudits_KnowledgeEntries_KnowledgeEntryId",
                        column: x => x.KnowledgeEntryId,
                        principalTable: "KnowledgeEntries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "KnowledgeEntryVersions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    KnowledgeEntryId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Kind = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    NormalizedTitle = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Body = table.Column<string>(type: "character varying(20000)", maxLength: 20000, nullable: false),
                    Tags = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'[]'::jsonb"),
                    ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Author = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KnowledgeEntryVersions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_KnowledgeEntryVersions_KnowledgeEntries_KnowledgeEntryId",
                        column: x => x.KnowledgeEntryId,
                        principalTable: "KnowledgeEntries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_knowledge_entries_project_scope_status",
                table: "KnowledgeEntries",
                columns: new[] { "ProjectId", "Scope", "Status" });

            migrationBuilder.CreateIndex(
                name: "ix_knowledge_entries_project_status_updated",
                table: "KnowledgeEntries",
                columns: new[] { "ProjectId", "Status", "UpdatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeEntries_RevisionOfEntryId",
                table: "KnowledgeEntries",
                column: "RevisionOfEntryId");

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeEntries_RoleId",
                table: "KnowledgeEntries",
                column: "RoleId");

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeEntries_SupersededById",
                table: "KnowledgeEntries",
                column: "SupersededById");

            migrationBuilder.CreateIndex(
                name: "ux_knowledge_entries_active_title",
                table: "KnowledgeEntries",
                columns: new[] { "ProjectId", "NormalizedTitle" },
                unique: true,
                filter: "\"Scope\" = 'Project' AND \"Status\" = 'Active'");

            migrationBuilder.CreateIndex(
                name: "ux_knowledge_entries_project_role_active",
                table: "KnowledgeEntries",
                columns: new[] { "ProjectId", "RoleId" },
                unique: true,
                filter: "\"Scope\" = 'Role' AND \"Status\" = 'Active'");

            migrationBuilder.CreateIndex(
                name: "ix_knowledge_audits_entry_created",
                table: "KnowledgeEntryAudits",
                columns: new[] { "KnowledgeEntryId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "ux_knowledge_versions_entry_version",
                table: "KnowledgeEntryVersions",
                columns: new[] { "KnowledgeEntryId", "Version" },
                unique: true);

            // Trigram title similarity is optional: a managed database may not allow creating
            // extensions. When pg_trgm is available the similarity index is created; otherwise
            // the service falls back to exact normalized-title matching.
            migrationBuilder.Sql("""
                DO $do$
                BEGIN
                    BEGIN
                        CREATE EXTENSION IF NOT EXISTS pg_trgm;
                    EXCEPTION WHEN OTHERS THEN
                        RAISE NOTICE 'pg_trgm extension could not be created: %', SQLERRM;
                    END;
                END
                $do$;
                """);

            // Generated tsvector column over title and body. Keeping it out of the EF model means
            // the app never writes it; PostgreSQL maintains it on every insert and update.
            migrationBuilder.Sql("""
                ALTER TABLE "KnowledgeEntries"
                    ADD COLUMN "SearchVector" tsvector
                    GENERATED ALWAYS AS (
                        to_tsvector('simple', coalesce("Title", '') || ' ' || coalesce("Body", ''))
                    ) STORED;
                """);

            migrationBuilder.Sql("""
                CREATE INDEX "ix_knowledge_entries_search_vector"
                    ON "KnowledgeEntries" USING gin ("SearchVector");
                """);

            migrationBuilder.Sql("""
                DO $do$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'pg_trgm') THEN
                        EXECUTE 'CREATE INDEX IF NOT EXISTS "ix_knowledge_entries_title_trgm" ON "KnowledgeEntries" USING gin ("NormalizedTitle" gin_trgm_ops)';
                    END IF;
                END
                $do$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "KnowledgeEntryAudits");

            migrationBuilder.DropTable(
                name: "KnowledgeEntryVersions");

            migrationBuilder.DropTable(
                name: "KnowledgeEntries");
        }
    }
}
